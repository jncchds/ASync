using System.Security.Cryptography;
using ASync.Client.Core.Media;
using ASync.Contracts;
using ASync.Engine.Backup;
using ASync.Engine.Local;
using ASync.Engine.Maintenance;
using ASync.Engine.Open;
using ASync.Engine.Repository;
using ASync.Engine.Storage;

namespace ASync.Client.Core.Sync;

/// <summary>
/// One backup run of an open-layout Backup folder (<c>docs/design/open-layout.md</c>, section 5): sync this device's files into
/// the live tree (files it replaces or deletes move into the history store first), snapshot the live tree as the storage has
/// it (files other programs put there included), then forget snapshots per the retention policy. No snapshot when the tree is
/// the newest snapshot's.
/// </summary>
public sealed class OpenBackupJob(OpenFolder open, DeviceFolderDto folder, Guid deviceId, string? deviceName, ILocalTree local, string stateDirectory)
{
    /// <summary>What changed locally since the last run (the agent's watcher), as for Mirror and TwoWay runs.</summary>
    public LocalChanges? Changes { get; init; }

    /// <summary>Takes uploads of new files over, so they go on without the app (iOS). Null: the run does them all.</summary>
    public IUploadHandOff? HandOff { get; init; }

    /// <summary>
    /// The photo library is read apart from the run (<see cref="PhotoIndexer"/>): a run before it is all known uploads what is known
    /// and makes no snapshot; the indexer runs the folder again as it reads more. False: the run reads the library itself, in slices.
    /// </summary>
    public bool LibraryReadElsewhere { get; init; }

    /// <summary>The first slice of a photo library that is not known yet; what it finds is uploaded, then each slice is twice as long.</summary>
    public TimeSpan FirstScan { get; init; } = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LongestScan = TimeSpan.FromMinutes(1);

    public sealed record Result(SyncResult Sync, BackupJobResult Backup);

    public async Task<Result> RunAsync(RunProgress? progress = null, CancellationToken ct = default)
    {
        BackupJob.RefuseMissing(local, folder);
        open.History.ParallelReads = BackupJob.GatewayReads;
        // Ends the reading of the history with the run, however that ends.
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var history = new Lazy<Task<KnownHistory>>(() => ReadHistoryAsync(progress, ending.Token));
        try { return await RunAsync(history, progress, ct); }
        finally
        {
            await ending.CancelAsync();
            if (history.IsValueCreated) await ((Task)history.Value).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>The newest snapshot and its files, with the history's index loaded.</summary>
    private sealed record KnownHistory(Snapshot? Parent, Dictionary<string, TreeNode> Referenced);

    /// <summary>
    /// Reads the history beside the run's uploads: a long one takes a minute on a phone, more than iOS may give the run, and new files
    /// do not need it. Only replacing or deleting a file of the storage does, and the snapshot.
    /// </summary>
    private async Task<KnownHistory> ReadHistoryAsync(RunProgress? progress, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Task.Yield(); // the run goes on at once
        await open.History.LoadIndexAsync(ct);
        var parent = await open.NewestSnapshotAsync(ct);
        var known = new KnownHistory(parent, await open.FilesAsync(parent, ct));
        progress?.Log?.Invoke($"Reading the snapshots beside the uploads took {RunProgress.Took(watch.Elapsed)}");
        return known;
    }

    private async Task<Result> RunAsync(Lazy<Task<KnownHistory>> history, RunProgress? progress, CancellationToken ct)
    {
        var next = HandOff is null ? null : NextUploads.Load(stateDirectory);

        // The storage is asked first while the history is not there yet: a new file has nothing to preserve, and does not wait for it.
        async Task<bool> PreserveAsync(string path, CancellationToken token)
        {
            if (!(history.IsValueCreated && history.Value.IsCompletedSuccessfully) && await open.Live.StatAsync(path, token) is not { IsDirectory: false }) return false;
            return await open.PreserveAsync(path, (await history.Value.WaitAsync(token)).Referenced, token);
        }

        Task<SyncResult> SyncAsync(ILocalTree tree, bool partial, (IReadOnlyList<StorageEntry>, IReadOnlyCollection<HandedUpload>)? listed) => new FolderSyncer(open.Live, tree, stateDirectory, new SyncOptions
        {
            Mode = SyncMode.Backup,
            Excludes = folder.AllExcludes,
            DeviceName = deviceName ?? Environment.MachineName,
            LocalChanges = partial ? null : Changes,
            Preserve = PreserveAsync,
            Listed = listed,
            Partial = partial,
            HandOff = HandOff,
            Next = next,
        }) { Progress = progress }.RunAsync(ct);

        var photos = local as MediaTree;
        var media = photos is null ? null : OpenMedia.Load(stateDirectory);
        if (next is { Files.Count: > 0 }) await HandOverNextAsync(next, photos, media, progress, ct);
        // Gives new photos their places; the storage's listing it made for that serves the sync too.
        async Task<(IReadOnlyList<StorageEntry>, IReadOnlyCollection<HandedUpload>)?> PlaceAsync(MediaTree tree)
        {
            var handed = HandOff?.Current ?? []; // before the listing: what had arrived by now is in it
            return await media!.PlaceAsync(tree, open.Live, folder.PathTemplate, deviceName, SamePhotoAsync, ct) is { } files ? (files, handed) : null;
        }
        var (early, earlyBytes) = (0, 0L);
        if (photos is not null && LibraryReadElsewhere && !photos.IsRead(out var known, out var all, ct))
        {
            // Only uploads, of what the indexer knows so far: nothing is deleted or forgotten and no snapshot is made until all is known.
            progress?.Step("Uploading the photos read so far");
            var part = photos.Partial();
            var sent = await SyncAsync(part, partial: true, await PlaceAsync(part));
            var none = new Snapshot { Id = "", Time = DateTimeOffset.UtcNow, Tree = default, Source = OpenFolder.SnapshotSource };
            return new Result(sent, new BackupJobResult(none, 0, Unchanged: true) { Scan = sent.Scan, Reading = (known, all) });
        }
        _ = history.Value; // started; waited for where it is needed
        if (photos is not null && !LibraryReadElsewhere)
        {
            // A large library takes minutes to read the first time, longer than iOS gives the app in the background: what is known
            // after each slice is uploaded before the next. Only uploads: what is not known yet is not deleted.
            for (var slice = FirstScan; !photos.Scan(slice, progress, ct); slice = slice * 2 < LongestScan ? slice * 2 : LongestScan)
            {
                var part = photos.Partial();
                var sent = await SyncAsync(part, partial: true, await PlaceAsync(part));
                (early, earlyBytes) = (early + sent.Uploaded, earlyBytes + sent.Bytes);
                if (sent.OverQuota) break; // the whole run below says so; the rest of the library is read on the way
            }
        }
        if (BackupJob.ShowsNothing(local)) BackupJob.RefuseEmptySource(local, (await history.Value.WaitAsync(ct)).Parent is not null);
        if (photos is not null) progress?.Step("Placing new photos");
        var sync = await SyncAsync(local, partial: false, photos is null ? null : await PlaceAsync(photos));
        sync.Uploaded += early;
        sync.Bytes += earlyBytes;
        if (!history.Value.IsCompleted) progress?.Step("Reading the snapshots");
        var (parent, referenced) = await history.Value.WaitAsync(ct);
        if (photos is not null) await media!.WriteSidecarsAsync(photos, open, referenced, sync.Pending, ct);

        progress?.Step("Making the snapshot");
        var options = new SnapshotOptions
        {
            DeviceId = deviceId.ToString(),
            Hostname = deviceName,
            Excludes = folder.AllExcludes,
            Skip = sync.Pending,
            Parent = parent,
            SkipIfUnchanged = true,
            LocalCopy = LocalCopy,
        };
        var snapshot = await new SnapshotRunner(open).RunAsync(options, progress, ct);
        if (snapshot.Id.Length == 0 || snapshot.Id == parent?.Id)
            return new Result(sync, new BackupJobResult(snapshot, 0, Unchanged: true) { Scan = sync.Scan });

        progress?.Step("Applying the retention policy");
        var forgotten = await new RepositoryMaintenance(open.History).ForgetAsync(BackupJob.Policy(folder), ct);
        return new Result(sync, new BackupJobResult(snapshot, forgotten.Count, Unchanged: false) { Scan = sync.Scan });
    }

    /// <summary>
    /// What the last run would have sent next goes to the system before anything else: nothing of the storage has to be known for it (the
    /// server refuses a path that has another file, and the comparison below then decides).
    /// </summary>
    private async Task HandOverNextAsync(NextUploads next, MediaTree? photos, OpenMedia? media, RunProgress? progress, CancellationToken ct)
    {
        progress?.Step("Handing the next files to the system");
        var tree = local;
        if (photos is not null)
        {
            // What is known of the library now, where earlier runs placed it.
            var known = photos.Partial();
            known.Placement = media!.Assets.ToDictionary(a => a.Key, a => a.Value.Path, StringComparer.Ordinal);
            tree = known;
        }
        var excludes = new Glob(folder.AllExcludes);
        var synced = SyncState.Load(Path.Combine(stateDirectory, FolderSyncer.StateFile)).Files;
        var taken = await next.OfferAsync(HandOff!,
            path => !excludes.Matches(path) && tree.Stat(path) is { IsFile: true } l ? (l.Size, l.Modified) : null,
            synced.ContainsKey, tree.OpenRead, progress, ct);
        progress?.Detail($"{taken:N0} file{(taken == 1 ? "" : "s")}");
    }

    /// <summary>Whether the live file at <paramref name="path"/> is this photo (a tree adopted with the folder).</summary>
    private async Task<bool> SamePhotoAsync(string path, MediaAsset asset, MediaResource resource, CancellationToken ct)
    {
        byte[] mine;
        await using (var stream = ((MediaTree)local).OpenResource(asset, resource)) mine = await SHA256.HashDataAsync(stream, ct);
        await using var there = await open.Live.OpenReadAsync(path, ct: ct);
        var theirs = await SHA256.HashDataAsync(there, ct);
        return mine.AsSpan().SequenceEqual(theirs);
    }

    /// <summary>This device's copy of a live file when it is the same (size and time): hashing it costs no download.</summary>
    private Stream? LocalCopy(string path, StorageEntry live)
    {
        try
        {
            return local.Stat(StoragePath.Normalize(path)) is { IsFile: true } mine && mine.Size == live.Size
                   && mine.Modified == (live.LastModified?.ToUnixTimeMilliseconds() ?? -1)
                ? local.OpenRead(path)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
