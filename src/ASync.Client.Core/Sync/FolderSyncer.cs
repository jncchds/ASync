using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using ASync.Contracts;
using ASync.Engine.Backup;
using ASync.Engine.Local;
using ASync.Engine.Open;
using ASync.Engine.Plain;
using ASync.Engine.Storage;

namespace ASync.Client.Core.Sync;

public sealed record SyncOptions
{
    public SyncMode Mode { get; init; } = SyncMode.TwoWay;
    public MirrorDirection? Direction { get; init; }
    public IReadOnlyList<string> Excludes { get; init; } = [];
    /// <summary>Name used in conflict copies: <c>report (conflict Laptop 2026-11-11 120000).pdf</c>.</summary>
    public string DeviceName { get; init; } = Environment.MachineName;
    public int VersionsKeepDays { get; init; } = 30;
    public int TrashKeepDays { get; init; } = 30;
    /// <summary>Skip the mass-deletion safety check (see <see cref="FolderSyncer"/>).</summary>
    public bool AllowMassDeletion { get; init; }
    /// <summary>Wait before continuing a broken-off download (times the attempt number; three attempts per run).</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>
    /// A local file modified less than this long ago is left alone in this run (no upload, download, delete or conflict
    /// for its path) and picked up by the next one: it may still be written to, and Android touches a new file's
    /// modification time again a few seconds after it was closed, which would otherwise upload it twice (two versions of
    /// the same content). Zero = off (the default; the Android agent uses a few seconds).
    /// </summary>
    public TimeSpan SettleTime { get; init; }
    /// <summary>
    /// The longest a file may be held back by <see cref="SettleTime"/> (task 26, the folder's cap of the wait after changes): a file
    /// first seen changing longer ago than this goes in the run anyway, so a file saved all day still syncs at least every cap.
    /// Null: no cap (a file modified within the settle time always waits).
    /// </summary>
    public TimeSpan? SettleCap { get; init; }
    /// <summary>
    /// When each held-back path was first seen changing, kept by the caller across runs (the agent's worker; in memory: after a
    /// restart the next run starts counting afresh). Paths are removed once they are synced or no longer changing.
    /// </summary>
    public IDictionary<string, DateTimeOffset>? FirstSeenChanging { get; init; }
    /// <summary>The first local change event the run was waiting for (the agent's watcher), as the earliest "first seen" of a path.</summary>
    public DateTimeOffset? ChangedSince { get; init; }
    /// <summary>The clock <see cref="SettleTime"/> is measured with.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    /// <summary>
    /// Whether a previous local path of the folder (the one its sync state was made at) is the same directory as this
    /// tree, written differently (<see cref="ILocalTreeFactory.SamePlace"/>): then the state is carried over instead of
    /// every file looking new or changed.
    /// </summary>
    public Func<string, bool>? SamePlace { get; init; }
    /// <summary>
    /// What changed locally since the last run (task 26, the agent's watcher): with a trustworthy set, only those paths are looked
    /// at and the rest of the tree is taken as the sync state recorded it. Null or <see cref="LocalChanges.Full"/>: the whole tree is
    /// walked, as before.
    /// </summary>
    public LocalChanges? LocalChanges { get; init; }
    /// <summary>
    /// What changed on the storage since the last run (task 26, the server's change log): with a usable cursor, only those paths are
    /// looked at on the storage. Null: the storage is listed in full every run, as before.
    /// </summary>
    public IRemoteChangeFeed? RemoteFeed { get; init; }
    /// <summary>List the storage in full this run, for this reason (the full-rescan schedule), whatever the change log says.</summary>
    public string? RemoteFullReason { get; init; }
    /// <summary>
    /// Backup folders of the open layout: called before the storage's file at a path is replaced or deleted, to keep it in the
    /// history store (<see cref="ASync.Engine.Open.OpenFolder.PreserveAsync"/>); true when it moved the file away. Such folders
    /// keep no versions or trash: their snapshots are the history.
    /// </summary>
    public Func<string, CancellationToken, Task<bool>>? Preserve { get; init; }
    /// <summary>
    /// The local side is not all there is (a photo library still being read): files missing from it are unknown, not deleted, so
    /// nothing is deleted or forgotten. A run over the whole follows.
    /// </summary>
    public bool Partial { get; init; }
    /// <summary>Takes uploads of new files over, so they go on without the app (Backup folders on iOS). Null: the run does them all.</summary>
    public IUploadHandOff? HandOff { get; init; }
    /// <summary>Kept up to date with the new files that would go next (<see cref="HandOff"/>), for the start of the next run.</summary>
    public NextUploads? Next { get; init; }
    /// <summary>
    /// The storage's files, listed moments ago by the caller, with <see cref="IUploadHandOff.Current"/> from before that listing: the
    /// run does not list them again. Null: it lists them itself.
    /// </summary>
    public (IReadOnlyList<StorageEntry> Files, IReadOnlyCollection<HandedUpload> Handed)? Listed { get; init; }
    /// <summary>Takes over what is left of large downloads when the app is left. Null: the run does them all.</summary>
    public IDownloadHandOff? Downloads { get; init; }
}

public sealed record SyncResult
{
    public int Uploaded { get; set; }
    public int Downloaded { get; set; }
    public int DeletedLocal { get; set; }
    public int DeletedRemote { get; set; }
    public int Conflicts { get; set; }
    public long Bytes { get; set; }
    /// <summary>Bytes of downloads that continued an interrupted one (already on this device, not fetched again).</summary>
    public long BytesResumed { get; set; }
    public List<string> Errors { get; } = [];
    /// <summary>Paths left for the next run because their local file changed moments ago (<see cref="SyncOptions.SettleTime"/>).</summary>
    public int Unsettled { get; set; }
    /// <summary>
    /// Files the system had to upload during this run (<see cref="SyncOptions.HandOff"/>). They may arrive at any moment, also while the
    /// run makes its snapshot: the run leaves them out of everything, the next one records them.
    /// </summary>
    public HashSet<string> Pending { get; } = new(StringComparer.Ordinal);
    public int HandedOff => Pending.Count;
    /// <summary>Files the system downloads (<see cref="SyncOptions.Downloads"/>): a later run puts them in place.</summary>
    public int Incoming { get; set; }
    /// <summary>The storage quota refused an upload.</summary>
    public bool OverQuota { get; set; }
    /// <summary>When the first of the <see cref="Unsettled"/> paths may go (settled, or held back for the cap): when to run again.</summary>
    public DateTimeOffset? SettlesAt { get; set; }
    /// <summary>How the local side was scanned: "full scan (reason)" or "N changed paths" (for the run's log line).</summary>
    public string Scan { get; set; } = "full scan";
    /// <summary>How the remote side was read: "full listing (reason)" or "N remote changes" (task 26).</summary>
    public string RemoteScan { get; set; } = "full listing";
    /// <summary>Paths the run could not finish (still changing, failed, not readable): the next incremental run looks at them again.</summary>
    public HashSet<string> Retry { get; } = new(StringComparer.Ordinal);
    /// <summary>True when this run changed the storage (other devices should sync).</summary>
    public bool ChangedRemote => Uploaded > 0 || DeletedRemote > 0;
    public bool Ok => Errors.Count == 0;
}

public class SyncRefusedException(string message) : Exception(message);

/// <summary>
/// Reconciles a local directory with a folder's plain-layout storage, file by file, with a three-way comparison:
/// the local file, the remote file, and both as they were after the last sync (<see cref="SyncState"/>).
/// <list type="bullet">
/// <item><b>TwoWay</b>: a change on one side is copied to the other. Changes on both sides to the same file make a
///   conflict copy (<c>name (conflict Device date).ext</c>) of the local version; both versions survive. A file
///   modified on one side and deleted on the other is kept. Identical files on both sides are adopted, not copied.</item>
/// <item><b>Mirror Upload</b>: storage is made equal to the local folder. <b>Mirror Download</b>: the reverse.</item>
/// </list>
/// Safety: nothing happens when the local folder does not exist (an unmounted disk), and a run that would delete
/// more than half of the known files (and over 10) stops with <see cref="SyncRefusedException"/>. Deleted local
/// files go to <c>.async/trash</c> inside the folder; overwritten and deleted remote files to the storage's
/// versions and trash. Only files are synced; empty directories are not.
/// </summary>
public sealed class FolderSyncer
{
    private const string LocalMeta = ".async";
    internal const string StateFile = "sync-state.json";
    private readonly PlainStore _remote;
    private readonly ILocalTree _tree;
    private readonly string _statePath;
    private readonly SyncOptions _options;
    private readonly Glob _excludes;
    private SyncState _state = new();
    private int _unsaved;
    private readonly System.Diagnostics.Stopwatch _sinceSave = System.Diagnostics.Stopwatch.StartNew();
    private static readonly TimeSpan CheckpointEvery = TimeSpan.FromSeconds(30);

    public FolderSyncer(IStorageBackend remote, string localRoot, string stateDirectory, SyncOptions options)
        : this(remote, new FileSystemTree(localRoot), stateDirectory, options) { }

    /// <param name="local">The device's side: a directory (<see cref="FileSystemTree"/>) or another <see cref="ILocalTree"/>.</param>
    public FolderSyncer(IStorageBackend remote, ILocalTree local, string stateDirectory, SyncOptions options)
    {
        _remote = new PlainStore(remote, options.Preserve);
        _tree = local;
        _statePath = Path.Combine(stateDirectory, StateFile);
        _options = options;
        _excludes = new Glob(options.Excludes);
        if (options.Mode == SyncMode.Backup && options.Preserve is null) throw new ArgumentException("A Backup folder's sync needs its history store.");
        if (options.Mode == SyncMode.Mirror && options.Direction is null) throw new ArgumentException("A Mirror folder needs a direction.");
    }

    private sealed record LocalFile(long Size, long Modified);
    private sealed record RemoteFile(long Size, long Modified);

    private enum Action { None, Upload, Download, DeleteLocal, DeleteRemote, Forget, Conflict, Compare }

    /// <summary>Where the run is (files and bytes of the plan, the current file), for the agent's status.</summary>
    public RunProgress? Progress { get; init; }

    /// <summary>What an action transfers, for the progress totals.</summary>
    private static long BytesOf(Action action, LocalFile? l, RemoteFile? r) => action switch
    {
        Action.Upload => l?.Size ?? 0,
        Action.Download or Action.Compare => r?.Size ?? 0,
        Action.Conflict => (l?.Size ?? 0) + (r?.Size ?? 0),
        _ => 0,
    };

    /// <summary>What the run would do, without doing it or writing anything (tests: the incremental scan against a full one).</summary>
    public async Task<IReadOnlyList<(string Path, string Action)>> PlanAsync(CancellationToken ct = default)
    {
        var (plan, _, _, _) = await PrepareAsync(save: false, ct);
        return [.. plan.Select(p => (p.Path, p.Action.ToString()))];
    }

    public async Task<SyncResult> RunAsync(CancellationToken ct = default)
    {
        var (plan, local, remote, result) = await PrepareAsync(save: true, ct);
        CheckMassDeletion(plan);
        if (Progress is { } progress)
        {
            long bytes = 0;
            var count = 0;
            foreach (var (path, action) in plan)
            {
                if (action is Action.None or Action.Forget) continue;
                count++;
                local.TryGetValue(path, out var l);
                remote.TryGetValue(path, out var r);
                bytes += BytesOf(action, l, r);
            }
            progress.AddTotals(count, bytes);
            progress.Step(count == 0 ? "Finishing (nothing to transfer)" : $"Applying {Count(count, "change")} ({ASync.Engine.Maintenance.ByteSize.Format(bytes)})");
        }
        return await ExecutePlanAsync(plan, local, remote, result, ct);
    }

    private async Task<(List<(string Path, Action Action)> Plan, Dictionary<string, LocalFile> Local, Dictionary<string, RemoteFile> Remote, SyncResult Result)>
        PrepareAsync(bool save, CancellationToken ct)
    {
        if (!_tree.Exists())
            throw new SyncRefusedException(_tree.UnavailableReason ?? (_tree.FileSystemPath is null
                ? $"The folder {_tree.Location} cannot be used (was it deleted, or its permission taken back?). Choose the folder again."
                : $"The folder {_tree.Location} does not exist (is the disk mounted?). Create it to start syncing into it."));

        var hadState = File.Exists(_statePath);
        _state = SyncState.Load(_statePath);
        var result = new SyncResult();
        var changes = _options.LocalChanges;
        var full = changes is null ? "no change tracking" : changes.FullReason;
        if (full is null && !hadState) full = "no sync state yet";
        if (_state.Location != _tree.Location)
        {
            if (_state.Location is { } previous && _options.SamePlace?.Invoke(previous) == true) Rebase();
            _state.Location = _tree.Location;
            if (save) SaveState();
            full ??= "the folder's location changed";
        }
        if (full is null && changes!.Subtrees!.Contains("")) full = "the folder itself was replaced";
        HashSet<string> unknown = new(StringComparer.Ordinal);
        Dictionary<string, LocalFile> local;
        if (full is null)
        {
            // The watcher reports no event for the root's own permissions: a root made unreadable must not pass as "no changes".
            ListOrRefuse("");
            Progress?.Step($"Checking {Count(changes!.Count, "changed local path")}");
            local = ScanChanged(changes!, result, unknown);
            result.Scan = $"{changes!.Count} changed path{(changes.Count == 1 ? "" : "s")}";
        }
        else
        {
            Progress?.Step($"Scanning the local folder ({full})");
            local = ScanLocal();
            Progress?.Detail(Count(local.Count, "file"));
            result.Scan = $"full scan ({full})";
        }
        // The remote side (task 26): the server's change log since the cursor, or a full listing.
        var excludesKey = string.Join('\n', _options.Excludes);
        var remoteFull = _options.RemoteFullReason;
        RemoteChanges? feed = null;
        if (_options.RemoteFeed is { } source)
        {
            var usable = remoteFull is null && hadState && _state.RemoteCursor is not null && _state.RemoteExcludes == excludesKey;
            Progress?.Step("Reading the storage's change log");
            feed = await source.ReadAsync(usable ? _state.RemoteCursor : null, ct);
            remoteFull ??= !hadState ? "no sync state yet"
                : _state.RemoteCursor is not null && _state.RemoteExcludes != excludesKey ? "the excludes changed"
                : feed.FullReason;
        }
        else remoteFull ??= "no change log";
        // Asked before the storage is listed: what had arrived by now is in the listing.
        var handed = _options.Listed?.Handed ?? _options.HandOff?.Current ?? [];
        Dictionary<string, RemoteFile> remote;
        if (remoteFull is null)
        {
            // The log has the storage's names: an encrypted folder's are turned back into the plaintext ones this run works with.
            var changed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var stored in feed!.Paths!)
            {
                var plain = _remote.Backend is EncryptedTreeBackend tree ? await tree.ToPlainAsync(stored, ct) : stored;
                if (plain is not null) changed.Add(plain);
            }
            changed.UnionWith(_state.RemoteRetry);
            Progress?.Step($"Looking at {Count(changed.Count, "remote change")}");
            remote = await ScanRemoteChangedAsync(changed, ct);
            result.RemoteScan = $"{changed.Count} remote change{(changed.Count == 1 ? "" : "s")}";
        }
        else if (_options.Listed is { } before)
        {
            remote = new Dictionary<string, RemoteFile>(StringComparer.Ordinal);
            foreach (var e in before.Files)
                if (!_excludes.Matches(e.Path)) remote[e.Path] = new RemoteFile(e.Size, e.LastModified?.ToUnixTimeMilliseconds() ?? 0);
            result.RemoteScan = $"full listing ({remoteFull})";
        }
        else
        {
            remote = new Dictionary<string, RemoteFile>(StringComparer.Ordinal);
            Progress?.Step($"Listing the storage ({remoteFull})");
            var listed = 0;
            await foreach (var e in _remote.ListFilesAsync(ct))
            {
                if (++listed % 500 == 0) Progress?.Detail($"{listed:N0} entries so far");
                if (!e.IsDirectory && !_excludes.Matches(e.Path))
                    remote[e.Path] = new RemoteFile(e.Size, e.LastModified?.ToUnixTimeMilliseconds() ?? 0);
            }
            Progress?.Detail(Count(remote.Count, "file"));
            result.RemoteScan = $"full listing ({remoteFull})";
        }
        _remoteCursor = feed?.Cursor;
        _remoteExcludes = excludesKey;

        var pending = RecordHandedOver(handed, remote, result, save);

        Progress?.Step("Comparing the two sides");
        var plan = new List<(string Path, Action Action)>();
        foreach (var path in local.Keys.Union(remote.Keys).Union(_state.Files.Keys).Distinct().Order(StringComparer.Ordinal))
        {
            if (unknown.Count > 0 && UnderAny(path, unknown))
            {
                result.Retry.Add(path); // could not be stat'ed: neither deleted nor changed this run (see ScanChanged)
                continue;
            }
            local.TryGetValue(path, out var l);
            remote.TryGetValue(path, out var r);
            _state.Files.TryGetValue(path, out var b);
            if (b is not null && _excludes.Matches(path)) { plan.Add((path, Action.Forget)); continue; }
            var action = Decide(l, r, b);
            if (_options.Partial && action is Action.DeleteRemote or Action.Forget) continue;
            if (action == Action.Upload && l is not null && pending.TryGetValue(path, out var h) && h.Size == l.Size && h.Modified == l.Modified)
                continue; // the system has it
            // Generated files (contacts without a version, sidecars) can change without a new size or time: their content decides.
            if (action == Action.None && _options.Mode == SyncMode.Backup && l is not null && _tree.AlwaysRead(path) && GeneratedHash(path) != b?.Hash)
                action = Action.Upload;
            if (action is not (Action.None or Action.Forget) && l is not null && Unsettled(path, l) is { } settlesAt)
            {
                result.Unsettled++;
                result.Retry.Add(path);
                if (result.SettlesAt is null || settlesAt < result.SettlesAt) result.SettlesAt = settlesAt;
                continue; // as if the path were not there this run: its state stays as it was
            }
            _options.FirstSeenChanging?.Remove(path);
            plan.Add((path, action));
        }
        return (_options.Mode == SyncMode.Backup ? NewFilesFirst(plan, remote) : plan, local, remote, result);
    }

    /// <summary>
    /// The uploads of files the storage does not have come first: they need nothing from the history, which may still be being read
    /// (<see cref="OpenBackupJob"/>). Not those at, above or below a path the plan deletes (a file that became a directory, a name that
    /// changed its case): they keep their place after the deletion.
    /// </summary>
    private static List<(string Path, Action Action)> NewFilesFirst(List<(string Path, Action Action)> plan, Dictionary<string, RemoteFile> remote)
    {
        var deleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var above = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, action) in plan)
            if (action == Action.DeleteRemote)
            {
                deleted.Add(path);
                for (var up = StoragePath.Parent(path); up.Length > 0; up = StoragePath.Parent(up)) above.Add(up);
            }
        bool First((string Path, Action Action) p)
        {
            if (p.Action != Action.Upload || remote.ContainsKey(p.Path)) return false;
            if (deleted.Count == 0) return true;
            if (above.Contains(p.Path)) return false;
            for (var at = p.Path; at.Length > 0; at = StoragePath.Parent(at))
                if (deleted.Contains(at)) return false;
            return true;
        }
        return [.. plan.OrderBy(p => First(p) ? 0 : 1)]; // stable
    }

    private async Task<SyncResult> ExecutePlanAsync(List<(string Path, Action Action)> plan, Dictionary<string, LocalFile> local,
        Dictionary<string, RemoteFile> remote, SyncResult result, CancellationToken ct)
    {
        try { return await ExecuteAllAsync(plan, local, remote, result, ct); }
        finally { _options.Next?.Save(); } // also when the run is stopped
    }

    private async Task<SyncResult> ExecuteAllAsync(List<(string Path, Action Action)> plan, Dictionary<string, LocalFile> local,
        Dictionary<string, RemoteFile> remote, SyncResult result, CancellationToken ct)
    {
        // Over the quota, the first refused upload says so and the rest are not tried this run (each would be refused);
        // downloads and deletions go on.
        var refusedByQuota = 0;
        _options.Downloads?.Keep([.. plan.Where(p => p.Action == Action.Download).Select(p => new OfferedUpload(p.Path, remote[p.Path].Size, remote[p.Path].Modified))]);
        var taken = await HandOverAsync(plan, 0, local, remote, result, ct);
        for (var i = 0; i < plan.Count; i++)
        {
            var (path, action) = plan[i];
            ct.ThrowIfCancellationRequested();
            // The system went through some of its uploads while this run did its own: it gets the next ones, so that its queue is full
            // whenever the app is left.
            if (action == Action.Upload && _uploadedSinceOffer && _options.HandOff is { HasRoom: true })
                taken.UnionWith(await HandOverAsync(plan, i, local, remote, result, ct));
            if (taken.Contains(path)) continue;
            local.TryGetValue(path, out var l);
            remote.TryGetValue(path, out var r);
            if (refusedByQuota > 0 && action is Action.Upload or Action.Conflict)
            {
                refusedByQuota++;
                result.Retry.Add(path);
                continue;
            }
            var counted = Progress is not null && action is not (Action.None or Action.Forget);
            if (counted)
            {
                Progress!.StartFile(path);
                Progress.Detail(Verb(action));
            }
            try
            {
                await ExecuteAsync(path, action, l, r, result, ct);
            }
            catch (LeftToSystemException)
            {
                result.Incoming++;
                result.Retry.Add(path); // looked at again next run, whatever the change log says then
            }
            catch (StorageQuotaExceededException e)
            {
                refusedByQuota++;
                result.Retry.Add(path);
                result.Errors.Insert(0, e.Message);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or HttpRequestException)
            {
                result.Retry.Add(path);
                result.Errors.Add($"{path}: {e.Message}");
            }
            if (counted) Progress!.FinishFile(BytesOf(action, l, r));
            // A checkpoint, so an interrupted run does not redo its transfers' bookkeeping: after 50 files, at most every 30 seconds
            // (the whole file is rewritten each time: every 50 files made the first sync of a large folder write gigabytes).
            if (++_unsaved >= 50 && _sinceSave.Elapsed >= CheckpointEvery) SaveState();
        }
        result.OverQuota = refusedByQuota > 0;
        if (refusedByQuota > 0) result.Errors.Add($"{refusedByQuota} file(s) not uploaded: over the storage quota.");

        _state.LastSync = DateTimeOffset.UtcNow;
        var cursorMoved = false;
        if (_options.RemoteFeed is not null)
        {
            // Where the log was before this run looked: what changed during the run is read again next time. What the run could
            // not finish is looked at on the storage again next run, whatever the log says then (task 26).
            cursorMoved = _state.RemoteCursor != _remoteCursor || _state.RemoteExcludes != _remoteExcludes;
            _state.RemoteCursor = _remoteCursor;
            _state.RemoteExcludes = _remoteExcludes;
            _state.RemoteRetry = [.. result.Retry.Order(StringComparer.Ordinal)];
        }
        if (!_options.Partial) await CleanUpIfDueAsync(ct);
        var dirty = _state.Dirty;
        SaveState();
        if (cursorMoved && !dirty) _state.SaveCursor(_statePath); // a few bytes, not the whole state
        return result;
    }

    /// <summary>
    /// Records the uploads the system finished since the last run (so a file deleted here meanwhile is deleted on the storage too) and
    /// returns those it still has.
    /// </summary>
    private Dictionary<string, HandedUpload> RecordHandedOver(IReadOnlyCollection<HandedUpload> handed, Dictionary<string, RemoteFile> remote, SyncResult result, bool save)
    {
        var pending = new Dictionary<string, HandedUpload>(StringComparer.Ordinal);
        var done = new List<string>();
        foreach (var h in handed)
        {
            if (!h.Done)
            {
                pending[h.Path] = h;
                result.Pending.Add(h.Path);
                continue;
            }
            done.Add(h.Path);
            if (_state.Files.ContainsKey(h.Path) || !remote.TryGetValue(h.Path, out var r) || r.Size != h.Size) continue;
            _state.Set(h.Path, new BaseEntry(h.Size, h.Modified, r.Size, r.Modified));
            result.Uploaded++;
            result.Bytes += h.Size;
        }
        if (!save || done.Count == 0) return pending;
        SaveState(); // before the system's record goes
        _options.HandOff!.Recorded(done);
        return pending;
    }

    /// <summary>Offers the plan's uploads of files the storage does not have to the system, before the run's own transfers.</summary>
    /// <param name="from">Where in the plan the run is.</param>
    private async Task<HashSet<string>> HandOverAsync(List<(string Path, Action Action)> plan, int from, Dictionary<string, LocalFile> local,
        Dictionary<string, RemoteFile> remote, SyncResult result, CancellationToken ct)
    {
        if (_options.HandOff is not { } handOff) return [];
        _uploadedSinceOffer = false;
        // First the large files whose next parts can go: they are not in the plan (the system has them).
        var offer = handOff.Current.Where(h => h is { Parts: true, Done: false } && local.TryGetValue(h.Path, out var l) && l.Size == h.Size && l.Modified == h.Modified)
            .Select(h => new OfferedUpload(h.Path, h.Size, h.Modified)).ToList();
        var known = offer.Count;
        var offered = offer.Select(o => o.Path).ToHashSet(StringComparer.Ordinal);
        offer.AddRange(plan.Skip(from).Where(p => p.Action == Action.Upload && !result.Pending.Contains(p.Path) && !offered.Contains(p.Path) && !_notHandedOver.Contains(p.Path) && !remote.ContainsKey(p.Path) && !_state.Files.ContainsKey(p.Path) && !_tree.AlwaysRead(p.Path))
            .Select(p => new OfferedUpload(p.Path, local[p.Path].Size, local[p.Path].Modified)));
        if (offer.Count == 0)
        {
            _options.Next?.Set([]);
            return [];
        }
        Progress?.Step("Handing new files to the system");
        HashSet<string> taken;
        var opened = new ConcurrentQueue<string>(); // several are read at once
        Stream Open(string path)
        {
            opened.Enqueue(path);
            return OpenLocal(path);
        }
        try { taken = (await handOff.OfferAsync(offer, Open, ct)).ToHashSet(StringComparer.Ordinal); }
        catch (OperationCanceledException) when (_options.Next is { } next)
        {
            var had = next.Interrupted(handOff, [.. offer.Skip(known)], opened);
            Progress?.HandedOver(had);
            throw;
        }
        // Files that wait for room are not the system's yet: not counted, and offered again.
        var waiting = handOff.Waiting.ToHashSet(StringComparer.Ordinal);
        Progress?.HandedOver(taken.Count - waiting.Count);
        result.Pending.UnionWith(taken);
        _uploadedSinceOffer = false;
        // With room left, what was not taken cannot be (unreadable now, too large for the server): not asked again in this run.
        if (handOff.HasRoom) _notHandedOver.UnionWith(offer.Skip(known).Select(o => o.Path).Where(o => !taken.Contains(o)));
        _options.Next?.Set(offer.Skip(known).Where(o => waiting.Contains(o.Path) || !taken.Contains(o.Path) && !_notHandedOver.Contains(o.Path)));
        Progress?.Detail(Count(taken.Count - waiting.Count, "file") + (waiting.Count > 0 ? $", {waiting.Count:N0} waiting for room" : ""));
        if (taken.Count < offer.Count - known) Progress?.Step("Uploading the rest");
        return taken;
    }

    private static string Count(int n, string noun) => $"{n:N0} {noun}{(n == 1 ? "" : "s")}";

    /// <summary>What an action does to its file, for the progress line.</summary>
    private static string Verb(Action action) => action switch
    {
        Action.Upload => "uploading",
        Action.Download => "downloading",
        Action.DeleteLocal => "moving to the local trash",
        Action.DeleteRemote => "deleting on the storage",
        Action.Conflict => "keeping both versions of a conflict",
        Action.Compare => "comparing contents",
        _ => action.ToString().ToLowerInvariant(),
    };

    private long? _remoteCursor;
    private string? _remoteExcludes;

    /// <summary>
    /// The remote side from the change log (task 26): every path the sync state knows, as it was after the last sync, with the
    /// changed paths looked at on the storage: a file stat'ed, a directory (moved as a whole) listed, a missing one gone with what
    /// was under it.
    /// </summary>
    private async Task<Dictionary<string, RemoteFile>> ScanRemoteChangedAsync(HashSet<string> changed, CancellationToken ct)
    {
        var remote = new Dictionary<string, RemoteFile>(_state.Files.Count, StringComparer.Ordinal);
        foreach (var (path, b) in _state.Files) remote[path] = new RemoteFile(b.RemoteSize, b.RemoteModified);
        var known = _state.Files.Keys.Order(StringComparer.Ordinal).ToArray();
        IEnumerable<string> KnownUnder(string dir)
        {
            var prefix = dir + "/";
            var i = Array.BinarySearch(known, prefix, StringComparer.Ordinal);
            if (i < 0) i = ~i;
            for (; i < known.Length && known[i].StartsWith(prefix, StringComparison.Ordinal); i++) yield return known[i];
        }
        foreach (var path in changed.Order(StringComparer.Ordinal))
        {
            if (path.Length == 0 || PlainStore.IsMeta(path) || _excludes.Matches(path)) continue;
            var e = await _remote.Backend.StatAsync(path, ct);
            if (e is null || e.IsDirectory)
            {
                remote.Remove(path);
                foreach (var k in KnownUnder(path)) remote.Remove(k);
            }
            if (e is null) continue;
            if (!e.IsDirectory)
            {
                remote[path] = new RemoteFile(e.Size, e.LastModified?.ToUnixTimeMilliseconds() ?? 0);
                continue;
            }
            await foreach (var f in _remote.Backend.ListAsync(path, recursive: true, ct))
                if (!f.IsDirectory && !PlainStore.IsMeta(f.Path) && !_excludes.Matches(f.Path))
                    remote[f.Path] = new RemoteFile(f.Size, f.LastModified?.ToUnixTimeMilliseconds() ?? 0);
        }
        return remote;
    }

    /// <summary>
    /// Modified within the settle time (a time in the future, a wrong clock, does not count as unsettled), and not held back for
    /// longer than the cap yet: then when it may go; null when it goes in this run.
    /// </summary>
    private DateTimeOffset? Unsettled(string path, LocalFile l)
    {
        if (_options.SettleTime <= TimeSpan.Zero) return null;
        var now = _options.Clock.GetUtcNow();
        var age = now.ToUnixTimeMilliseconds() - l.Modified;
        if (age < 0 || age >= _options.SettleTime.TotalMilliseconds) return null;
        var settles = DateTimeOffset.FromUnixTimeMilliseconds(l.Modified) + _options.SettleTime;
        if (_options.SettleCap is not { } cap) return settles;
        var seen = _options.FirstSeenChanging;
        if (seen is null || !seen.TryGetValue(path, out var first))
        {
            first = _options.ChangedSince is { } since && since < now ? since : now;
            seen?.TryAdd(path, first);
        }
        if (now - first >= cap) return null; // held back long enough: it goes now, even while it still changes
        return settles < first + cap ? settles : first + cap;
    }

    private Action Decide(LocalFile? l, RemoteFile? r, BaseEntry? b)
    {
        var localChanged = b is null ? l is not null : l is null || l.Size != b.LocalSize || l.Modified != b.LocalModified;
        var remoteChanged = b is null ? r is not null : r is null || r.Size != b.RemoteSize || r.Modified != b.RemoteModified;

        switch (_options.Mode, _options.Direction)
        {
            case (SyncMode.Mirror, MirrorDirection.Upload):
                if (l is null) return r is not null ? Action.DeleteRemote : Action.Forget;
                if (b is null && r is not null && l.Size == r.Size) return Action.Compare; // adopting a tree that is already there
                return localChanged || remoteChanged || r is null ? Action.Upload : Action.None;

            case (SyncMode.Mirror, MirrorDirection.Download):
                if (r is null) return l is not null ? Action.DeleteLocal : Action.Forget;
                return localChanged || remoteChanged || l is null ? Action.Download : Action.None;

            // Backup (open layout): this device's files go up; the storage keeps files other devices or programs put there, and
            // a file someone else changed there stays theirs until this device changes its own copy.
            case (SyncMode.Backup, _):
                if (l is null)
                    return b is null ? Action.None
                        : r is not null && !remoteChanged ? Action.DeleteRemote : Action.Forget;
                if (r is null) return Action.Upload;
                if (b is null) return l.Size == r.Size ? Action.Compare : Action.Upload; // adopting a tree that is already there
                return localChanged ? Action.Upload : Action.None;
        }

        // TwoWay
        if (!localChanged && !remoteChanged) return Action.None;
        if (localChanged && !remoteChanged) return l is not null ? Action.Upload : r is not null ? Action.DeleteRemote : Action.Forget;
        if (!localChanged) return r is not null ? Action.Download : l is not null ? Action.DeleteLocal : Action.Forget;

        // Changed on both sides.
        if (l is null && r is null) return Action.Forget;
        if (r is null) return Action.Upload;   // modified here, deleted there: keep it
        if (l is null) return Action.Download; // deleted here, modified there: keep it
        return l.Size == r.Size ? Action.Compare : Action.Conflict;
    }

    private void CheckMassDeletion(List<(string Path, Action Action)> plan)
    {
        // A Backup run's deletions go into the history store (Preserve), and an emptied source is refused before (RefuseEmptySource):
        // a phone choosing fewer calendars or albums drops most of the tree legitimately.
        if (_options.AllowMassDeletion || _options.Mode == SyncMode.Backup) return;
        var known = _state.Files.Count;
        foreach (var (kind, label) in new[] { (Action.DeleteRemote, "on the storage"), (Action.DeleteLocal, "on this device") })
        {
            var count = plan.Count(p => p.Action == kind);
            if (count > 10 && count > known / 2)
                throw new SyncRefusedException(
                    $"This sync would delete {count} of {known} files {label}. Nothing was changed. If that is intended, sync with --allow-mass-delete; " +
                    "otherwise check that the folder and its storage are the right ones.");
        }
    }

    private async Task ExecuteAsync(string path, Action action, LocalFile? l, RemoteFile? r, SyncResult result, CancellationToken ct)
    {
        switch (action)
        {
            case Action.None:
                return;
            case Action.Forget:
                _state.Remove(path);
                return;
            case Action.Upload:
                await UploadAsync(path, l!, result, ct);
                return;
            case Action.Download:
                await DownloadAsync(path, r!, l, result, ct, _options.Downloads);
                return;
            case Action.DeleteRemote:
                await _remote.DeleteAsync(path, ct);
                _state.Remove(path);
                result.DeletedRemote++;
                return;
            case Action.DeleteLocal:
                MoveToLocalTrash(path);
                _state.Remove(path);
                result.DeletedLocal++;
                return;
            case Action.Compare:
                // The same size and time, or the same content: one file in both places (a tree adopted with its first sync).
                if ((Adopting && l!.Modified == r!.Modified) || await SameContentAsync(path, ct))
                {
                    // Same file on both sides (e.g. the first sync of a folder that already existed in both places).
                    _state.Set(path, new BaseEntry(l!.Size, l.Modified, r!.Size, r.Modified, GeneratedHash(path)));
                    return;
                }
                if (Adopting) await UploadAsync(path, l!, result, ct);
                else await ResolveConflictAsync(path, r!, result, ct);
                return;
            case Action.Conflict:
                await ResolveConflictAsync(path, r!, result, ct);
                return;
        }
    }

    /// <summary>
    /// The same name for the same file (path, size, modification time): an interrupted upload or download of it is
    /// continued next time (the gateway keeps acknowledged parts per upload name; downloads keep their partial file).
    /// </summary>
    private static string TransferKey(string path, long size, long modified) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{path}\n{size}\n{modified}")))[..32];

    private async Task UploadAsync(string path, LocalFile l, SyncResult result, CancellationToken ct)
    {
        var hash = GeneratedHash(path); // a generated file's new content may have the old size and time: not the old upload's key
        await using (var stream = OpenLocal(path))
            await _remote.PutAsync(path, stream, DateTimeOffset.FromUnixTimeMilliseconds(l.Modified), ct: ct,
                uploadKey: TransferKey(hash is null ? path : $"{path}\n{hash}", l.Size, l.Modified));
        var stat = await _remote.Backend.StatAsync(path, ct) ?? throw new IOException("The uploaded file is not on the storage.");
        // The local values from the scan: if the file changed during the upload, the next run sees it as changed.
        _state.Set(path, new BaseEntry(l.Size, l.Modified, stat.Size, stat.LastModified?.ToUnixTimeMilliseconds() ?? 0, hash));
        result.Uploaded++;
        result.Bytes += l.Size;
        _uploadedSinceOffer = true;
        _options.Next?.Sent(path);
    }

    /// <summary>The run uploaded a file itself since it last offered any to the system.</summary>
    private bool _uploadedSinceOffer;

    private readonly HashSet<string> _notHandedOver = new(StringComparer.Ordinal);

    private async Task DownloadAsync(string path, RemoteFile r, LocalFile? expected, SyncResult result, CancellationToken ct, IDownloadHandOff? system = null)
    {
        var target = StoragePath.Normalize(path);
        // Named after the remote version, and kept when the download breaks off: the next attempt (in this run, or the
        // next one, even after a restart) continues from what is already here with a ranged read.
        var temp = $"{LocalMeta}/tmp/{TransferKey(path, r.Size, r.Modified)}.part";
        var done = false;
        RecordedHash? recorded = null;
        var asked = false; // a read from the server said what hash the file should have, or that none is known
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var have = SizeOf(temp) ?? 0;
                if (have > r.Size) { _tree.DeleteFile(temp); have = 0; }
                if (attempt == 1 && have > 0) result.BytesResumed += have;
                try
                {
                    if (have < r.Size || r.Size == 0)
                    {
                        await using var input = system is null
                            ? await _remote.Backend.OpenReadAsync(PlainStore.CheckPath(path), have, ct: ct)
                            : await system.OpenReadAsync(path, r.Size, r.Modified, have, ct);
                        if (input is IHasRecordedHash known) (recorded, asked) = (known.Recorded, true);
                        await using var output = _tree.OpenAppend(temp);
                        if (Progress is null)
                        {
                            await input.CopyToAsync(output, ct);
                        }
                        else
                        {
                            // The same copy, telling the progress how far it got after each buffer.
                            var buffer = new byte[1 << 20];
                            var copied = have;
                            int read;
                            while ((read = await input.ReadAsync(buffer, ct)) > 0)
                            {
                                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                                copied += read;
                                Progress.FileBytes(copied);
                            }
                        }
                    }
                    break;
                }
                catch (Exception e) when (attempt < 3 && e is IOException or HttpRequestException && e is not (StorageNotFoundException or LeftToSystemException)
                                          && !ct.IsCancellationRequested)
                {
                    await Task.Delay(_options.RetryDelay * attempt, ct);
                }
            }
            if (SizeOf(temp) != r.Size)
            {
                _tree.DeleteFile(temp);
                throw new IOException("The download did not match the size on the storage; it will be tried again next time.");
            }
            // Read from elsewhere (fetched by the system), or complete before this run: ask.
            if (!asked && r.Size > 0 && _remote.Backend is IContentHashing hashing) recorded = await hashing.RecordedAsync(PlainStore.CheckPath(path), ct);
            if (recorded is not null && recorded.Size == r.Size && recorded.Modified == r.Modified)
            {
                byte[] content;
                await using (var stream = _tree.OpenRead(temp)) content = await ContentHash.ComputeAsync(stream, recorded.PartSize, ct: ct);
                if (!string.Equals(Convert.ToHexStringLower(content), recorded.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    _tree.DeleteFile(temp);
                    throw new IOException("The download is not the file that was stored: it was damaged on the way or on the storage. The file here was left as it is.");
                }
            }
            // Trees that cannot set modification times (Android's document trees) keep the time of the download: the
            // sync state records what the file has afterwards, so it does not look changed next time.
            if (r.Modified > 0 && _tree.CanSetModified) _tree.TrySetModified(temp, r.Modified);

            // Someone edited the local file while we downloaded: leave it, the next run sees a conflict.
            var now = Stat(path);
            if (now != expected) throw new IOException("The local file changed during the sync; it will be handled next time.");

            _tree.Move(temp, target, overwrite: true);
            done = true;
            system?.Done(path);
        }
        finally
        {
            // A complete download that could not be put in place is of no use later; a partial one is.
            if (!done && SizeOf(temp) is long size && size >= r.Size) _tree.DeleteFile(temp);
        }
        var written = Stat(path)!;
        _state.Set(path, new BaseEntry(written.Size, written.Modified, r.Size, r.Modified));
        result.Downloaded++;
        result.Bytes += r.Size;
    }

    /// <summary>The local version is renamed to a conflict copy and uploaded; the remote version takes the original name.</summary>
    private async Task ResolveConflictAsync(string path, RemoteFile r, SyncResult result, CancellationToken ct)
    {
        var copy = ConflictName(path);
        _tree.Move(StoragePath.Normalize(path), StoragePath.Normalize(copy), overwrite: false);
        var moved = Stat(copy)!;
        await UploadAsync(copy, moved, result, ct);
        await DownloadAsync(path, r, expected: null, result, ct);
        result.Conflicts++;
    }

    private string ConflictName(string path)
    {
        var dir = StoragePath.Parent(path);
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        var device = new string(_options.DeviceName.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == '/' ? '_' : c).ToArray());
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture);
        for (var n = 1; ; n++)
        {
            var candidate = StoragePath.FitName(name, $" (conflict {device} {stamp}{(n > 1 ? $" {n}" : "")})", ext);
            var full = dir.Length == 0 ? candidate : $"{dir}/{candidate}";
            if (_tree.Stat(StoragePath.Normalize(full)) is null) return full;
        }
    }

    /// <summary>Only this device's files go up (Backup, Mirror Upload): a storage file that differs is replaced, not a conflict.</summary>
    private bool Adopting => _options.Mode == SyncMode.Backup || _options is { Mode: SyncMode.Mirror, Direction: MirrorDirection.Upload };

    /// <summary>The storage file's hash comes from the gateway when it can tell it (the server reads the file), else from reading it.</summary>
    private async Task<bool> SameContentAsync(string path, CancellationToken ct)
    {
        byte[] localHash;
        await using (var stream = OpenLocal(path)) localHash = await SHA256.HashDataAsync(stream, ct);
        var remoteHash = _remote.Backend is IContentHashing hashing ? await hashing.Sha256Async(path, ct) : null;
        if (remoteHash is null)
        {
            await using var remote = await _remote.OpenReadAsync(path, ct);
            remoteHash = await SHA256.HashDataAsync(remote, ct);
        }
        return localHash.AsSpan().SequenceEqual(remoteHash);
    }

    private void MoveToLocalTrash(string path)
    {
        var source = StoragePath.Normalize(path);
        if (_tree.Stat(source) is not { IsFile: true }) return;
        var stamp = DateTime.UtcNow.ToString(TrashStamp, CultureInfo.InvariantCulture);
        _tree.Move(source, $"{LocalMeta}/trash/{stamp}/{source}", overwrite: true);
    }

    private const string TrashStamp = "yyyyMMdd'T'HHmmss'Z'";

    /// <summary>When a local trash directory was made: its name (the time of the deletion), else its modification time.</summary>
    private static DateTimeOffset TrashedAt(LocalEntry dir) =>
        DateTimeOffset.TryParseExact(dir.Name, TrashStamp, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at
            : DateTimeOffset.FromUnixTimeMilliseconds(dir.Modified);

    /// <summary>Once a day: the storage's versions and trash, and the local trash, past their retention.</summary>
    private async Task CleanUpIfDueAsync(CancellationToken ct)
    {
        if (_state.LastCleanUp is { } last && DateTimeOffset.UtcNow - last < TimeSpan.FromDays(1)) return;
        Progress?.Step("Cleaning up old versions and trash");
        await _remote.CleanUpAsync(TimeSpan.FromDays(_options.VersionsKeepDays), TimeSpan.FromDays(_options.TrashKeepDays), ct: ct);
        const string localTrash = $"{LocalMeta}/trash";
        if (_tree.Stat(localTrash) is { IsDirectory: true })
            foreach (var dir in _tree.List(localTrash))
                if (dir.IsDirectory && TrashedAt(dir) < DateTimeOffset.UtcNow.AddDays(-_options.TrashKeepDays))
                    _tree.DeleteDirectory($"{localTrash}/{dir.Name}");
        // Partial downloads nobody continued (the file changed or went away on the storage meanwhile).
        const string localTemp = $"{LocalMeta}/tmp";
        if (_tree.Stat(localTemp) is { IsDirectory: true })
            foreach (var file in _tree.List(localTemp))
                if (file.IsFile && file.Modified < DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds())
                    _tree.DeleteFile($"{localTemp}/{file.Name}");
        _state.LastCleanUp = DateTimeOffset.UtcNow;
    }

    private Dictionary<string, LocalFile> ScanLocal()
    {
        var files = new Dictionary<string, LocalFile>(StringComparer.Ordinal);
        // A directory we cannot read must not look empty: the plan would delete its files on the storage (TwoWay) or
        // download them again over it. Such a run fails instead, with nothing changed.
        var pending = new Stack<string>([""]);
        while (pending.TryPop(out var dir))
        {
            IReadOnlyList<LocalEntry> entries;
            try
            {
                entries = _tree.List(dir);
            }
            catch (UnauthorizedAccessException)
            {
                // The whole tree was taken away meanwhile (Android's All files access turned off): say that.
                if (_tree.UnavailableReason is { } reason) throw new SyncRefusedException(reason);
                var where = dir.Length == 0 ? _tree.Location : _tree is FileSystemTree fs ? fs.Full(dir) : $"{dir} in {_tree.Location}";
                throw new SyncRefusedException($"Cannot read {where} (permission denied). Nothing was changed: fix its permissions, or exclude it.");
            }
            foreach (var entry in entries)
            {
                var relative = dir.Length == 0 ? entry.Name : $"{dir}/{entry.Name}";
                if (relative == LocalMeta || entry.Name.EndsWith(".async-tmp", StringComparison.Ordinal) || _excludes.Matches(relative)) continue;
                switch (entry.Kind)
                {
                    case LocalEntryKind.Directory: pending.Push(relative); break;
                    case LocalEntryKind.File:
                        files[relative] = new LocalFile(entry.Size, entry.Modified);
                        if (files.Count % 500 == 0) Progress?.Detail($"{files.Count:N0} files so far");
                        break;
                    // symlinks are not synced
                }
            }
        }
        return files;
    }

    /// <summary>A directory's entries; one we cannot read refuses the run (it must not look empty, see <see cref="ScanLocal"/>).</summary>
    private IReadOnlyList<LocalEntry> ListOrRefuse(string dir)
    {
        try
        {
            return _tree.List(dir);
        }
        catch (UnauthorizedAccessException)
        {
            if (_tree.UnavailableReason is { } reason) throw new SyncRefusedException(reason);
            var where = dir.Length == 0 ? _tree.Location : _tree is FileSystemTree fs ? fs.Full(dir) : $"{dir} in {_tree.Location}";
            throw new SyncRefusedException($"Cannot read {where} (permission denied). Nothing was changed: fix its permissions, or exclude it.");
        }
    }

    private bool Skipped(string relative, string name) =>
        relative == LocalMeta || name.EndsWith(".async-tmp", StringComparison.Ordinal) || _excludes.Matches(relative);

    /// <summary>Every file under <paramref name="start"/> (a directory), as <see cref="ScanLocal"/> walks the whole tree.</summary>
    private void Walk(string start, Dictionary<string, LocalFile?> into)
    {
        var pending = new Stack<string>([start]);
        while (pending.TryPop(out var dir))
            foreach (var entry in ListOrRefuse(dir))
            {
                var relative = dir.Length == 0 ? entry.Name : $"{dir}/{entry.Name}";
                if (Skipped(relative, entry.Name)) continue;
                if (entry.Kind == LocalEntryKind.Directory) pending.Push(relative);
                else if (entry.Kind == LocalEntryKind.File) into[relative] = new LocalFile(entry.Size, entry.Modified);
            }
    }

    /// <summary>
    /// The incremental scan (task 26): only the paths the watcher recorded are looked at; every other path the sync state knows is
    /// taken as it was after the last sync (unchanged, since nothing was recorded for it). For each recorded path:
    /// <list type="bullet">
    /// <item>a file: stat'ed;</item>
    /// <item>a directory: listed (its direct files stat'ed, its subdirectories nobody knows walked whole); one that appeared (a
    ///   <see cref="LocalChanges.Subtrees"/> path: created, or renamed into place) is walked whole, since what was in it arrived
    ///   without events of its own;</item>
    /// <item>gone: it and every known path under it are gone, but only once a listing of its parent confirms it (see
    ///   <see cref="ConfirmedAbsent"/>): a path that cannot be looked at goes into <paramref name="unknown"/> and is neither deleted
    ///   nor changed in this run (an error for it, and it is looked at again next run).</item>
    /// </list>
    /// The same refusal as a full scan applies to directories that cannot be listed.
    /// </summary>
    private Dictionary<string, LocalFile> ScanChanged(LocalChanges changes, SyncResult result, HashSet<string> unknown)
    {
        var known = _state.Files.Keys.Order(StringComparer.Ordinal).ToArray();
        IEnumerable<string> KnownUnder(string dir)
        {
            var prefix = dir + "/";
            var i = Array.BinarySearch(known, prefix, StringComparer.Ordinal);
            if (i < 0) i = ~i;
            for (; i < known.Length && known[i].StartsWith(prefix, StringComparison.Ordinal); i++) yield return known[i];
        }

        var observed = new Dictionary<string, LocalFile?>(StringComparer.Ordinal);
        var listings = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
        foreach (var path in changes.All.Distinct().Order(StringComparer.Ordinal))
        {
            if (Excluded(path)) continue; // the watcher records only the directory above an excluded path; a caller's set may not
            if (path.Length == 0)
            {
                ListDirectory("", walkUnknown: true);
                continue;
            }
            LocalEntry? e;
            try { e = _tree.Stat(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Unknown(path, ex.Message);
                continue;
            }
            switch (e)
            {
                case null:
                    switch (ConfirmedAbsent(path, listings))
                    {
                        case true:
                            observed[path] = null;
                            foreach (var k in KnownUnder(path)) observed[k] = null;
                            break;
                        case false:
                            Unknown(path, "it could not be looked at");
                            break;
                        default: // there after all (created between the two looks): the next run sees its event
                            result.Retry.Add(path);
                            Unknown(path, null);
                            break;
                    }
                    break;
                case { IsFile: true }:
                    observed[path] = new LocalFile(e.Size, e.Modified);
                    foreach (var k in KnownUnder(path)) observed[k] = null; // was a directory
                    break;
                case { IsDirectory: true }:
                    if (path == "" || changes.Subtrees!.Contains(path) || !KnownUnder(path).Any())
                    {
                        foreach (var k in KnownUnder(path)) observed[k] = null; // whatever is not found again is gone
                        Walk(path, observed);
                    }
                    else ListDirectory(path, walkUnknown: true);
                    if (_state.Files.ContainsKey(path)) observed[path] = null; // was a file
                    break;
                default: // a symlink now: not synced, like in a full scan
                    observed[path] = null;
                    foreach (var k in KnownUnder(path)) observed[k] = null;
                    break;
            }
        }

        // The state's paths as they were, with what was looked at on top.
        var local = new Dictionary<string, LocalFile>(_state.Files.Count, StringComparer.Ordinal);
        foreach (var (path, b) in _state.Files)
            if (!observed.ContainsKey(path) && !(unknown.Count > 0 && UnderAny(path, unknown)))
                local[path] = new LocalFile(b.LocalSize, b.LocalModified);
        foreach (var (path, l) in observed)
            if (l is not null) local[path] = l;
            else local.Remove(path);
        return local;

        void Unknown(string path, string? why)
        {
            unknown.Add(path);
            result.Retry.Add(path);
            if (why is not null) result.Errors.Add($"{path}: {why}; it is looked at again next time (nothing was deleted)");
        }

        // A directory that changed (a file came or went, its own times): its direct entries. A subdirectory nobody knows is new
        // (created before the watcher saw it, or its events were filtered): walked whole. Known direct files not listed are gone.
        void ListDirectory(string dir, bool walkUnknown)
        {
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in ListOrRefuse(dir))
            {
                var relative = dir.Length == 0 ? entry.Name : $"{dir}/{entry.Name}";
                if (Skipped(relative, entry.Name)) continue;
                listed.Add(relative);
                if (entry.Kind == LocalEntryKind.File) observed[relative] = new LocalFile(entry.Size, entry.Modified);
                else if (entry.Kind == LocalEntryKind.Directory && walkUnknown && !KnownUnder(relative).Any()) Walk(relative, observed);
            }
            var prefixLength = dir.Length == 0 ? 0 : dir.Length + 1;
            foreach (var k in dir.Length == 0 ? known : KnownUnder(dir))
                if (k.IndexOf('/', prefixLength) < 0 && !listed.Contains(k) && !observed.ContainsKey(k))
                    observed[k] = null;
        }
    }

    /// <summary>
    /// Whether a path that stat'ed as missing is really gone: its parent lists without it (true), cannot be looked at (false), or
    /// lists it after all (null). A stat cannot tell "not there" from "not allowed to look" (.NET's <c>Exists</c> is false for
    /// both); a listing can. A missing parent is checked the same way, up to the folder itself.
    /// </summary>
    private bool? ConfirmedAbsent(string path, Dictionary<string, HashSet<string>?> listings)
    {
        var parent = StoragePath.Parent(path);
        var name = path[(parent.Length == 0 ? 0 : parent.Length + 1)..];
        if (!listings.TryGetValue(parent, out var names))
        {
            try { names = [.. _tree.List(parent).Select(e => e.Name)]; }
            catch (UnauthorizedAccessException) { names = null; }
            catch (IOException) when (parent.Length > 0)
            {
                // The parent is not there either (or not readable): settle that first.
                listings[parent] = null;
                return ConfirmedAbsent(parent, listings);
            }
            catch (IOException) { names = null; }
            listings[parent] = names;
        }
        if (names is null)
            return parent.Length > 0 && ConfirmedAbsent(parent, listings) == true; // a gone parent takes its children with it
        return names.Contains(name) ? null : true;
    }

    /// <summary>Whether the path, or a directory it is in, is excluded or ours (as a full scan skips them).</summary>
    private bool Excluded(string path)
    {
        if (path.Length == 0) return false;
        var parts = path.Split('/');
        for (var i = 1; i <= parts.Length; i++)
            if (Skipped(string.Join('/', parts, 0, i), parts[i - 1])) return true;
        return false;
    }

    /// <summary>Whether the path or one of its parents is in the set.</summary>
    private static bool UnderAny(string path, HashSet<string> set)
    {
        for (var p = path; ; p = StoragePath.Parent(p))
        {
            if (set.Contains(p)) return true;
            if (p.Length == 0) return false;
        }
    }

    private LocalFile? Stat(string path) =>
        _tree.Stat(StoragePath.Normalize(path)) is { IsFile: true } e ? new LocalFile(e.Size, e.Modified) : null;

    private long? SizeOf(string path) => _tree.Stat(path) is { IsFile: true } e ? e.Size : null;

    private Stream OpenLocal(string path) => _tree.OpenRead(StoragePath.Normalize(path));

    /// <summary>Backup mode, a file the local tree generates (<see cref="ILocalTree.AlwaysRead"/>): the SHA-256 of its content; else null.</summary>
    private string? GeneratedHash(string path)
    {
        if (_options.Mode != SyncMode.Backup || !_tree.AlwaysRead(path)) return null;
        try
        {
            using var stream = OpenLocal(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; } // the upload reports it
    }

    /// <summary>
    /// The folder now reaches the same files another way (Android: the real path of a document tree). Its sync state stays:
    /// only the local times it recorded are taken over from the new tree where the file is the same size and its time
    /// differs by less than two seconds (another API may round differently, FAT keeps two-second times). A file changed
    /// since the last sync still differs in size or time and is synced as usual; nothing is uploaded again, nothing becomes
    /// a conflict.
    /// </summary>
    private void Rebase()
    {
        foreach (var (path, b) in _state.Files.ToList())
        {
            LocalEntry? e;
            try { e = _tree.Stat(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (e is { IsFile: true } && e.Size == b.LocalSize && e.Modified != b.LocalModified && Math.Abs(e.Modified - b.LocalModified) < 2000)
                _state.Set(path, b with { LocalModified = e.Modified });
        }
    }

    /// <summary>Writes the state only when it changed (a no-change run writes nothing locally).</summary>
    private void SaveState()
    {
        _state.SaveIfDirty(_statePath);
        _unsaved = 0;
        _sinceSave.Restart();
    }

    /// <summary>How many times the last run wrote <c>sync-state.json</c> (tests and measurements).</summary>
    public int StateWrites => _state.Saves;
}
