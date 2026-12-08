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

    public sealed record Result(SyncResult Sync, BackupJobResult Backup);

    public async Task<Result> RunAsync(RunProgress? progress = null, CancellationToken ct = default)
    {
        BackupJob.RefuseMissing(local, folder);
        progress?.Step("Reading the snapshots");
        await open.History.LoadIndexAsync(ct);
        var parent = await open.NewestSnapshotAsync(ct);
        BackupJob.RefuseEmptySource(local, parent is not null);
        var referenced = await open.FilesAsync(parent, ct);

        var photos = local as MediaTree;
        var media = photos is null ? null : OpenMedia.Load(stateDirectory);
        if (photos is not null) await media!.PlaceAsync(photos, open.Live, folder.PathTemplate, deviceName, SamePhotoAsync, ct);

        var sync = await new FolderSyncer(open.Live, local, stateDirectory, new SyncOptions
        {
            Mode = SyncMode.Backup,
            Excludes = folder.AllExcludes,
            DeviceName = deviceName ?? Environment.MachineName,
            LocalChanges = Changes,
            Preserve = (path, token) => open.PreserveAsync(path, referenced, token),
        }) { Progress = progress }.RunAsync(ct);
        if (photos is not null) await media!.WriteSidecarsAsync(photos, open, referenced, ct);

        progress?.Step("Making the snapshot");
        var options = new SnapshotOptions
        {
            DeviceId = deviceId.ToString(),
            Hostname = deviceName,
            Excludes = folder.AllExcludes,
            Parent = parent,
            SkipIfUnchanged = true,
            LocalCopy = LocalCopy,
        };
        var snapshot = await new SnapshotRunner(open).RunAsync(options, progress, ct);
        if (parent is not null && snapshot.Id == parent.Id)
            return new Result(sync, new BackupJobResult(snapshot, 0, Unchanged: true) { Scan = sync.Scan });

        progress?.Step("Applying the retention policy");
        var forgotten = await new RepositoryMaintenance(open.History).ForgetAsync(BackupJob.Policy(folder), ct);
        return new Result(sync, new BackupJobResult(snapshot, forgotten.Count, Unchanged: false) { Scan = sync.Scan });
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
