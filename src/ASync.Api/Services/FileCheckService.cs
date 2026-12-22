using System.Diagnostics;
using System.Security.Cryptography;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine;
using ASync.Engine.Maintenance;
using ASync.Engine.Open;
using ASync.Engine.Plain;
using ASync.Engine.Repository;
using ASync.Engine.Storage;

namespace ASync.Api.Services;

/// <summary>
/// Checks the stored files of a folder of any type against the size, time and hash recorded for them (<see cref="FileHashes"/>).
/// <list type="bullet">
/// <item>Every file's size and time is compared; a share of the bytes (<see cref="Folder.CheckReadDataPercent"/>) is read, the files
///   not read for the longest time first, so repeated checks get through all of them.</item>
/// <item>The same time but another size or content: damaged. Another time: changed outside ASync (Nextcloud), and recorded anew.</item>
/// <item>Files without a hash (stored before hashes were kept, or put there by another program) are read once to record it. In a Backup folder
///   the newest snapshot's file ids tell whether they are still what was backed up. A check reads for at most <see cref="MaxDuration"/>;
///   what is left is done from the next day on (<see cref="Folder.FilesWithoutHash"/>).</item>
/// </list>
/// Devices may sync meanwhile: a file that changes while it is read is left for the next check.
/// </summary>
public class FileCheckService(IFileHashRepository hashes, BackupRepositoryService repositories, TimeProvider clock, ILogger<FileCheckService> logger)
{
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromHours(1);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public sealed record Result(int Files, int Read, int Recorded, int WithoutHash, List<string> Damaged)
    {
        public string Summary
        {
            get
            {
                if (Damaged.Count > 0)
                    return $"{Damaged.Count} of {Files} stored files are damaged: {string.Join(", ", Damaged.Take(10))}{(Damaged.Count > 10 ? $" and {Damaged.Count - 10} more" : "")}.";
                return $"{Files} files have the right size, {Read} were read and match their hash"
                       + (Recorded > 0 ? $", {Recorded} hashes recorded" : "")
                       + (WithoutHash > 0 ? $"; {WithoutHash} files have no hash yet, continued tomorrow" : "") + ".";
            }
        }
    }

    public async Task<Result> RunAsync(Folder folder, IStorageBackend backend, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        var known = (await hashes.GetAllAsync(folder.Id)).ToDictionary(h => h.Path, StringComparer.Ordinal);
        var files = new List<StorageEntry>();
        await foreach (var e in backend.ListAsync("", recursive: true, ct))
            if (!e.IsDirectory && FileHashes.Tracks(folder, e.Path) && !IsOwn(e.Path)) files.Add(e);

        // Hashes of files deleted outside ASync. An upload under way has one before it is in place.
        var there = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var gone = known.Values.Where(h => !there.Contains(h.Path) && h.RecordedAt < Now - TimeSpan.FromDays(1)).Select(h => h.Path).ToList();
        foreach (var some in gone.Chunk(1000)) await hashes.DeleteAsync(folder.Id, some);

        var damaged = new List<string>();
        var (read, recorded, without) = (0, 0, 0);
        var budget = files.Sum(f => f.Size) / 100.0 * folder.CheckReadDataPercent;
        var history = await HistoryAsync(folder, backend, files.Any(f => !known.ContainsKey(f.Path)), ct);

        // Damaged ones first (are they still?), then those not looked at for the longest time.
        var ordered = files.Select(f => (File: f, Hash: known.GetValueOrDefault(f.Path)))
            .OrderByDescending(x => x.Hash is { Damaged: true }).ThenBy(x => x.Hash is null ? DateTime.MaxValue : x.Hash.CheckedAt ?? x.Hash.RecordedAt);
        foreach (var (file, hash) in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var mayRead = folder.CheckReadDataPercent > 0 && watch.Elapsed < MaxDuration;
            var modified = file.LastModified?.ToUnixTimeMilliseconds();
            var sameTime = hash?.Modified is { } m && m == modified;
            if (hash is null || (!sameTime && hash.Size != file.Size))
            {
                if (!mayRead) { without++; continue; }
                switch (await RecordAsync(folder, backend, file, hash, history, ct))
                {
                    case true: recorded++; break;
                    case false: damaged.Add(file.Path); break;
                }
                continue;
            }
            if (sameTime && hash.Size != file.Size)
            {
                if (!await UnchangedAsync(folder, backend, file, hash, ct)) continue;
                damaged.Add(file.Path);
                await MarkAsync(hash, damaged: true);
                continue;
            }
            if (!mayRead || (budget <= 0 && !hash.Damaged && sameTime))
            {
                if (hash.Damaged) damaged.Add(file.Path);
                continue;
            }
            budget -= file.Size;
            if (await ReadAsync(backend, file.Path, hash.PartSize, null, ct) is not { } content) continue;
            read++;
            if (content.AsSpan().SequenceEqual(hash.Sha256))
            {
                hash.Modified = modified; // a storage copied without its times
                if (await UnchangedAsync(folder, backend, file, hash, ct)) await MarkAsync(hash, damaged: false);
            }
            else if (!sameTime)
            {
                if (await RecordAsync(folder, backend, file, hash, history: null, ct) == true) recorded++;
            }
            // Read once more: a bad read is not a bad file.
            else if (await ReadAsync(backend, file.Path, hash.PartSize, null, ct) is { } again && !again.AsSpan().SequenceEqual(hash.Sha256)
                     && await UnchangedAsync(folder, backend, file, hash, ct))
            {
                damaged.Add(file.Path);
                await MarkAsync(hash, damaged: true);
            }
        }
        folder.FilesWithoutHash = folder.CheckReadDataPercent > 0 ? without : 0;
        return new Result(files.Count, read, recorded, without, await NamesAsync(folder, history, damaged, ct));
    }

    /// <summary>ASync's own small files that change without going through the gateway, and uploads that are not in place yet.</summary>
    private static bool IsOwn(string path) =>
        path is OpenFolder.LayoutPath or OpenLayoutConverter.StatePath || path.StartsWith(PlainStore.Incoming + "/", StringComparison.Ordinal);

    private Task MarkAsync(FileHash hash, bool damaged)
    {
        hash.Damaged = damaged;
        if (!damaged) hash.CheckedAt = Now;
        return hashes.SaveAsync(hash);
    }

    /// <summary>Whether neither the file nor what is recorded for it changed since this check looked.</summary>
    private async Task<bool> UnchangedAsync(Folder folder, IStorageBackend backend, StorageEntry file, FileHash? hash, CancellationToken ct) =>
        await backend.StatAsync(file.Path, ct) is { IsDirectory: false } now && now.Size == file.Size && now.LastModified == file.LastModified
        && (await hashes.GetAsync(folder.Id, file.Path))?.RecordedAt == hash?.RecordedAt;

    /// <summary>Null: the file is gone.</summary>
    private static async Task<byte[]?> ReadAsync(IStorageBackend backend, string path, int partSize, IncrementalHash? also, CancellationToken ct)
    {
        try
        {
            await using var content = await backend.OpenReadAsync(path, ct: ct);
            return await ContentHash.ComputeAsync(content, partSize, also, ct);
        }
        catch (StorageNotFoundException) { return null; }
    }

    /// <summary>
    /// Reads a file and records its hash. False: it is not what the newest snapshot has under the same size and time, so it is damaged and
    /// nothing is recorded. Null: it changed or went meanwhile.
    /// </summary>
    private async Task<bool?> RecordAsync(Folder folder, IStorageBackend backend, StorageEntry file, FileHash? before, History? history, CancellationToken ct)
    {
        var (plain, node) = history is null ? (null, null) : await history.FindAsync(file, ct);
        using var id = node is not null && !history!.Encrypted ? IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, history.Folder.History.Keys.IdKey) : null;
        if (await ReadAsync(backend, file.Path, 0, id, ct) is not { } content) return null;
        if (node is not null)
        {
            string? actual = null;
            try
            {
                if (id is not null) actual = Convert.ToHexStringLower(id.GetHashAndReset());
                else
                {
                    await using var decrypted = await history!.Folder.Live.OpenReadAsync(plain!, ct: ct);
                    actual = await FileId.ComputeAsync(history.Folder.History.Keys.IdKey, decrypted, ct);
                }
            }
            catch (StorageNotFoundException) { return null; }
            catch (Exception e) when (e is CryptographicException or InvalidDataException) { } // not even readable
            if (actual != node.Hash) return await UnchangedAsync(folder, backend, file, before, ct) ? false : null;
        }
        if (!await UnchangedAsync(folder, backend, file, before, ct)) return null;
        await hashes.SaveAsync(new FileHash
        {
            FolderId = folder.Id, Path = file.Path, Size = file.Size, Modified = file.LastModified?.ToUnixTimeMilliseconds(), Sha256 = content,
            RecordedAt = Now, CheckedAt = Now,
        });
        return true;
    }

    /// <summary>The newest snapshot's files, when the server can read the folder.</summary>
    private sealed record History(OpenFolder Folder, bool Encrypted, Dictionary<string, TreeNode> Newest)
    {
        public async Task<(string? Plain, TreeNode? Node)> FindAsync(StorageEntry file, CancellationToken ct)
        {
            var plain = await PlainAsync(file.Path, ct);
            // Size and time as the live tree tells them: an encrypted file is larger on the storage.
            return plain is not null && Newest.TryGetValue(plain, out var node) && node.Hash is not null
                   && await Folder.Live.StatAsync(plain, ct) is { } live && Repository.Matches(live, node) ? (plain, node) : (plain, null);
        }

        public async Task<string?> PlainAsync(string stored, CancellationToken ct) => Folder.Live is EncryptedTreeBackend tree ? await tree.ToPlainAsync(stored, ct) : stored;
    }

    private async Task<History?> HistoryAsync(Folder folder, IStorageBackend backend, bool files, CancellationToken ct)
    {
        if (!BackupRepositoryService.ServerReadable(folder) || folder.Layout != FolderLayout.Open) return null;
        try
        {
            var open = await repositories.OpenFolderAsync(folder, backend, ct);
            var newest = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
            if (files && folder.Mode == SyncMode.Backup && (await open.History.ListSnapshotsAsync(ct)).LastOrDefault() is { } snapshot)
            {
                await open.History.LoadIndexAsync(ct);
                var stack = new Stack<(string Path, BlobId Tree)>([("", snapshot.Tree)]);
                while (stack.TryPop(out var dir))
                    foreach (var node in (await open.History.LoadTreeAsync(dir.Tree, ct)).Nodes)
                    {
                        var path = dir.Path.Length == 0 ? node.Name : $"{dir.Path}/{node.Name}";
                        if (node.Subtree is { } sub) stack.Push((path, sub));
                        else newest[path] = node;
                    }
            }
            return new History(open, open.Live is EncryptedTreeBackend, newest);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The repository check reports a history that cannot be read; the files are still compared with their hashes.
            logger.LogWarning("The history of folder {FolderId} could not be read for its file check: {Message}", folder.Id, e.Message);
            return null;
        }
    }

    /// <summary>The names as the owner knows them, where the server can read them.</summary>
    private static async Task<List<string>> NamesAsync(Folder folder, History? history, List<string> stored, CancellationToken ct)
    {
        var names = new List<string>();
        foreach (var path in stored)
        {
            string? plain = folder.Encryption == FolderEncryption.None ? path : null;
            try { if (history is not null) plain = await history.PlainAsync(path, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { }
            names.Add(plain ?? $"{path} (encrypted name)");
        }
        return names;
    }
}
