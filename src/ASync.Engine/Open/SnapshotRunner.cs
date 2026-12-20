using ASync.Engine.Backup;
using ASync.Engine.Plain;
using ASync.Engine.Repository;
using ASync.Engine.Storage;

namespace ASync.Engine.Open;

public sealed record SnapshotOptions
{
    public string? DeviceId { get; init; }
    public string? Hostname { get; init; }
    public IReadOnlyList<string> Excludes { get; init; } = [];
    /// <summary>
    /// Files that may be arriving just now: left out, the next snapshot has them. When nothing else is there, none is saved: the parent
    /// is returned, or without one a snapshot with an empty id.
    /// </summary>
    public IReadOnlySet<string>? Skip { get; init; }
    /// <summary>The folder's newest snapshot: files with the same size and time keep its node without being read.</summary>
    public Snapshot? Parent { get; init; }
    /// <summary>Save no snapshot when the tree is the parent's (returns the parent with this run's stats).</summary>
    public bool SkipIfUnchanged { get; init; }
    /// <summary>
    /// The device's own copy of a live file, when it has one with the same size and time (it just uploaded it): hashing it
    /// costs no download. Null: read from the storage.
    /// </summary>
    public Func<string, StorageEntry, Stream?>? LocalCopy { get; init; }
}

/// <summary>
/// Snapshots an open-layout folder's live tree as it is on the storage (files other programs put there included). Nothing
/// is chunked: a file node refers to its content by file id (<see cref="TreeNode.Hash"/>), and the bytes stay in the live
/// file until ASync replaces or deletes it (<see cref="OpenFolder.PreserveAsync"/>). Only the tree objects are written.
/// </summary>
public sealed class SnapshotRunner(OpenFolder folder)
{
    private const int MaxReportedErrors = 100;

    public async Task<Snapshot> RunAsync(SnapshotOptions? options = null, IProgress<BackupProgress>? progress = null, CancellationToken ct = default)
    {
        options ??= new SnapshotOptions();
        var history = folder.History;
        await using var repoLock = await history.LockAsync(exclusive: false, "snapshot", ct);
        await history.LoadIndexAsync(ct);
        var excludes = new Glob(options.Excludes);
        var stats = new SnapshotStats();
        var lastRefresh = DateTimeOffset.UtcNow;

        // One recursive listing of the live tree; directories follow from the files' paths.
        var directories = new Dictionary<string, List<StorageEntry>>(StringComparer.Ordinal) { [""] = [] };
        var subdirectories = new Dictionary<string, List<string>>(StringComparer.Ordinal) { [""] = [] };
        await foreach (var entry in folder.Live.ListAsync("", recursive: true, ct))
        {
            if (entry.IsDirectory || !OpenFolder.IsSnapshotted(entry.Path) || entry.Name.EndsWith(".async-tmp", StringComparison.Ordinal) || Excluded(entry.Path)
                || options.Skip?.Contains(entry.Path) == true) continue;
            var parent = StoragePath.Parent(entry.Path);
            for (var dir = parent; !directories.ContainsKey(dir); dir = StoragePath.Parent(dir))
            {
                directories[dir] = [];
                subdirectories.TryAdd(dir, []);
                var up = StoragePath.Parent(dir);
                if (!subdirectories.TryGetValue(up, out var siblings)) subdirectories[up] = siblings = [];
                siblings.Add(dir);
            }
            directories[parent].Add(entry);
        }

        bool Excluded(string path)
        {
            for (var p = path; p.Length > 0; p = StoragePath.Parent(p))
                if (excludes.Matches(p)) return true;
            return false;
        }

        async Task<BlobId> SnapshotDirectoryAsync(string relative, BlobId? parentTree)
        {
            Dictionary<string, TreeNode> previous = [];
            if (parentTree is BlobId pid)
            {
                try { previous = (await history.LoadTreeAsync(pid, ct)).Nodes.ToDictionary(n => n.Name, StringComparer.Ordinal); }
                catch (Exception e) when (e is not OperationCanceledException) { Error(relative, e); }
            }
            var nodes = new List<TreeNode>();
            foreach (var sub in subdirectories[relative])
            {
                var name = sub[(sub.LastIndexOf('/') + 1)..];
                previous.TryGetValue(name, out var old);
                var subtree = await SnapshotDirectoryAsync(sub, old?.Type == NodeType.Directory ? old.Subtree : null);
                stats.Directories++;
                nodes.Add(new TreeNode { Name = name, Type = NodeType.Directory, Subtree = subtree });
            }
            foreach (var file in directories[relative])
            {
                ct.ThrowIfCancellationRequested();
                previous.TryGetValue(file.Name, out var old);
                try { nodes.Add(await FileNodeAsync(file, old)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
                {
                    Error(file.Path, e);
                    if (old is not null) nodes.Add(old); // keep what the parent had rather than dropping it
                }
                progress?.Report(new BackupProgress(file.Path, stats.FilesNew + stats.FilesChanged + stats.FilesUnmodified, stats.BytesProcessed, 0));
                if (DateTimeOffset.UtcNow - lastRefresh > TimeSpan.FromMinutes(5))
                {
                    lastRefresh = DateTimeOffset.UtcNow;
                    await repoLock.RefreshAsync(ct);
                }
            }
            return await history.SaveTreeAsync(new Tree(nodes), ct);
        }

        async Task<TreeNode> FileNodeAsync(StorageEntry file, TreeNode? old)
        {
            var modified = file.LastModified?.ToUnixTimeMilliseconds() ?? 0;
            if (old is { Type: NodeType.File } && (old.Hash is not null || old.Content is not null) && old.Size == file.Size && old.Modified == modified)
            {
                stats.FilesUnmodified++;
                return old;
            }
            string hash;
            await using (var input = options.LocalCopy?.Invoke(file.Path, file) ?? await folder.Live.OpenReadAsync(file.Path, ct: ct))
                hash = await FileId.ComputeAsync(history.Keys.IdKey, input, ct);
            stats.BytesProcessed += file.Size;
            if (old is null) stats.FilesNew++;
            else stats.FilesChanged++;
            return new TreeNode { Name = file.Name, Type = NodeType.File, Size = file.Size, Modified = modified, Hash = hash };
        }

        void Error(string path, Exception e)
        {
            if (stats.Errors.Count < MaxReportedErrors) stats.Errors.Add($"{path}: {e.Message}");
        }

        var treeId = await SnapshotDirectoryAsync("", options.Parent?.Tree);
        await history.FlushAsync(ct);
        if (options.SkipIfUnchanged && options.Parent is { } same && same.Tree == treeId && stats.Errors.Count == 0)
            return same with { Stats = stats };
        if (options.Skip is { Count: > 0 } && stats.FilesNew + stats.FilesChanged + stats.FilesUnmodified == 0 && stats.Errors.Count == 0)
            return (options.Parent ?? new Snapshot { Id = "", Time = DateTimeOffset.UtcNow, Tree = treeId, Source = OpenFolder.SnapshotSource }) with { Stats = stats };

        var snapshot = new Snapshot
        {
            Id = Repository.Repository.NewSnapshotId(),
            Time = DateTimeOffset.UtcNow,
            Tree = treeId,
            Source = OpenFolder.SnapshotSource,
            DeviceId = options.DeviceId,
            Hostname = options.Hostname ?? Environment.MachineName,
            Parent = options.Parent?.Id,
            Stats = stats,
        };
        await history.SaveSnapshotAsync(snapshot, ct);
        return snapshot;
    }
}
