using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Open;
using ASync.Engine.Plain;
using ASync.Engine.Storage;

namespace ASync.Api.Services;

/// <summary>
/// Keeps every stored file's hash (<see cref="FileHash"/>): recorded when the gateway stores a file, moved and dropped with it.
/// <see cref="FileCheckService"/> compares the storage with them, and devices compare what they download.
/// </summary>
public class FileHashes(IFileHashRepository hashes, TimeProvider clock)
{
    /// <summary>
    /// The files a hash is kept for: the folder's own, its versions, trash and photo details. Not the history store, whose packs are named by
    /// their hash and checked by the repository check, and no Backup folder in the repository layout, which is nothing but that.
    /// </summary>
    public static bool Tracks(Folder folder, string path) =>
        (folder.Mode != SyncMode.Backup || folder.Layout == FolderLayout.Open)
        && !path.StartsWith(OpenFolder.HistoryPath + "/", StringComparison.Ordinal);

    private static bool IsIncoming(string path) => path.StartsWith(PlainStore.Incoming + "/", StringComparison.Ordinal);

    /// <summary>A file was stored at <paramref name="path"/> with this content.</summary>
    public async Task WrittenAsync(Folder folder, IStorageBackend backend, string path, long size, byte[] sha256, int partSize, CancellationToken ct)
    {
        path = StoragePath.Normalize(path);
        if (!Tracks(folder, path)) return;
        // An upload's first place needs no time: the file is moved in a moment, and gets it then.
        var modified = IsIncoming(path) ? null : (await backend.StatAsync(path, ct))?.LastModified?.ToUnixTimeMilliseconds();
        await hashes.SaveAsync(new FileHash
        {
            FolderId = folder.Id, Path = path, Size = size, Modified = modified, Sha256 = sha256, PartSize = partSize, RecordedAt = clock.GetUtcNow().UtcDateTime,
        });
    }

    public async Task MovedAsync(Folder folder, IStorageBackend backend, string from, string to, CancellationToken ct)
    {
        (from, to) = (StoragePath.Normalize(from), StoragePath.Normalize(to));
        if (!Tracks(folder, from) && !Tracks(folder, to)) return;
        var there = await backend.StatAsync(to, ct);
        var known = await hashes.GetAsync(folder.Id, from);
        // Whatever was at the new place is gone, also when nothing is known about what took it.
        await hashes.DeleteAsync(folder.Id, known is null ? [to] : [from]);
        if (known is null || there is not { IsDirectory: false } || !Tracks(folder, to)) return;
        known.Path = to;
        // The size stays the uploaded one: a storage that kept less is found out by it.
        known.Modified = there.LastModified?.ToUnixTimeMilliseconds();
        await hashes.SaveAsync(known);
    }

    public Task DeletedAsync(Folder folder, string path) =>
        Tracks(folder, path = StoragePath.Normalize(path)) ? hashes.DeleteAsync(folder.Id, [path]) : Task.CompletedTask;

    /// <summary>What a device reading the file can compare it with; null when nothing is known.</summary>
    public async Task<RecordedHash?> RecordedAsync(Folder folder, string path) =>
        Tracks(folder, path = StoragePath.Normalize(path)) && await hashes.GetAsync(folder.Id, path) is { Modified: { } modified } h
            ? new RecordedHash(Convert.ToHexStringLower(h.Sha256), h.Size, modified, h.PartSize) : null;
}
