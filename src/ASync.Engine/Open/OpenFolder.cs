using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ASync.Engine.Crypto;
using ASync.Engine.Plain;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Engine.Open;

/// <summary><c>.async/layout.json</c>: marks an open-layout folder and says whether its tree is encrypted. Never encrypted.</summary>
public sealed record LayoutFile(string Format, int Version, string Id, string Encryption, DateTimeOffset Created)
{
    public const string OpenFormat = "async-open";
    public const string None = "none";
    public const string Encrypted = "encrypted";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(LayoutFile))]
internal partial class OpenJson : JsonSerializerContext;

/// <summary>
/// An open-layout folder (<c>docs/design/open-layout.md</c>): the live tree as it is, plain or encrypted
/// (<see cref="Live"/>), and its history store, a repository under <c>.async/history/</c> (<see cref="History"/>).
/// </summary>
public sealed class OpenFolder : ILiveTreeAccess
{
    public const string LayoutPath = ".async/layout.json";
    public const string HistoryPath = ".async/history";

    /// <summary>Photos folders' sidecars: the one part of <c>.async</c> that snapshots hold (design section 7).</summary>
    public const string MediaPath = ".async/media";

    /// <summary>Whether a path of the storage is part of the folder's snapshots: the tree, and <see cref="MediaPath"/>.</summary>
    public static bool IsSnapshotted(string path) =>
        !PlainStore.IsMeta(path) || path.StartsWith(MediaPath + "/", StringComparison.Ordinal);

    /// <summary>The source of every snapshot an open-layout folder makes (one tree, whoever makes it).</summary>
    public const string SnapshotSource = "folder";

    private OpenFolder(IStorageBackend storage, LayoutFile layout, Repo history)
    {
        Storage = storage;
        Layout = layout;
        History = history;
        if (Encrypted)
        {
            var tree = new EncryptedTreeBackend(storage, new OpenKeys(history.Keys));
            Live = tree;
            Cipher = tree.Content;
        }
        else
        {
            Live = storage;
        }
        history.LiveTree = this;
    }

    /// <summary>The folder's storage as it is (stored names and bytes).</summary>
    public IStorageBackend Storage { get; }
    public LayoutFile Layout { get; }
    public Repo History { get; }

    /// <summary>The live tree in plaintext (names and contents); the same as <see cref="Storage"/> when not encrypted.</summary>
    public IStorageBackend Live { get; }

    public bool Encrypted => Layout.Encryption == LayoutFile.Encrypted;
    private ContentCipher? Cipher { get; }

    public static IStorageBackend HistoryBackend(IStorageBackend storage) => new PrefixedBackend(storage, HistoryPath, ownsInner: false);

    public static async Task<LayoutFile?> ReadLayoutAsync(IStorageBackend storage, CancellationToken ct = default)
    {
        try { return JsonSerializer.Deserialize(await storage.ReadAllBytesAsync(LayoutPath, ct), OpenJson.Default.LayoutFile); }
        catch (StorageNotFoundException) { return null; }
    }

    /// <summary>
    /// Makes an open-layout folder where <paramref name="storage"/> points: the history store protected by
    /// <paramref name="keyFiles"/> (an <see cref="KeyKind.Open"/> one for an unencrypted folder), then <c>layout.json</c>.
    /// Whatever is already there stays (adopting an existing tree); a repository or an open-layout folder is refused.
    /// </summary>
    public static async Task<OpenFolder> CreateAsync(IStorageBackend storage, bool encrypted, RepositoryKeys keys, IReadOnlyCollection<KeyFile> keyFiles,
        CancellationToken ct = default)
    {
        if (await ReadLayoutAsync(storage, ct) is not null) throw new InvalidOperationException("This directory already is an ASync folder.");
        if (await Repo.ExistsAsync(storage, ct)) throw new InvalidOperationException("This directory holds a backup repository: convert it instead.");
        if (encrypted && keyFiles.Any(k => k.Kind == KeyKind.Open)) throw new ArgumentException("An encrypted folder's key must not be open.", nameof(keyFiles));
        var historyBackend = HistoryBackend(storage);
        var history = await Repo.ExistsAsync(historyBackend, ct)
            ? await Repo.OpenWithKeysAsync(historyBackend, keys, ct) // a creation that was interrupted before layout.json
            : await Repo.InitAsync(historyBackend, keys, keyFiles, ct: ct);
        var layout = new LayoutFile(LayoutFile.OpenFormat, 1, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            encrypted ? LayoutFile.Encrypted : LayoutFile.None, DateTimeOffset.UtcNow);
        await storage.WriteAllBytesAsync(LayoutPath, JsonSerializer.SerializeToUtf8Bytes(layout, OpenJson.Default.LayoutFile), ct);
        return new OpenFolder(storage, layout, history);
    }

    /// <summary>Writes <c>layout.json</c> (a conversion changes its encryption).</summary>
    public static Task WriteLayoutAsync(IStorageBackend storage, LayoutFile layout, CancellationToken ct = default) =>
        storage.WriteAllBytesAsync(LayoutPath, JsonSerializer.SerializeToUtf8Bytes(layout, OpenJson.Default.LayoutFile), ct);

    /// <summary>The folder over an existing history store, writing <c>layout.json</c> when it is missing (a conversion's last step).</summary>
    public static async Task<OpenFolder> OpenOrCreateAsync(IStorageBackend storage, bool encrypted, Repo history, CancellationToken ct = default)
    {
        if (await ReadLayoutAsync(storage, ct) is { } existing) return new OpenFolder(storage, existing, history);
        var layout = new LayoutFile(LayoutFile.OpenFormat, 1, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            encrypted ? LayoutFile.Encrypted : LayoutFile.None, DateTimeOffset.UtcNow);
        await WriteLayoutAsync(storage, layout, ct);
        return new OpenFolder(storage, layout, history);
    }

    /// <summary>Creates an unencrypted folder (its history keys in an open key file).</summary>
    public static Task<OpenFolder> CreateUnencryptedAsync(IStorageBackend storage, CancellationToken ct = default)
    {
        var keys = RepositoryKeys.Generate();
        return CreateAsync(storage, encrypted: false, keys, [KeyFile.ForOpen(keys)], ct);
    }

    /// <summary>
    /// Opens the folder. <paramref name="openHistory"/> opens the history store with whatever the caller holds (a server
    /// key, unlocked keys…); an unencrypted folder's store opens with any of them (its key file is open).
    /// </summary>
    public static async Task<OpenFolder> OpenAsync(IStorageBackend storage, Func<IStorageBackend, Task<Repo>> openHistory, CancellationToken ct = default)
    {
        var layout = await ReadLayoutAsync(storage, ct) ?? throw new InvalidOperationException("No ASync folder here (.async/layout.json is missing).");
        if (layout.Format != LayoutFile.OpenFormat || layout.Version > 1)
            throw new InvalidOperationException($"This folder uses layout {layout.Format} {layout.Version}; this version of ASync reads {LayoutFile.OpenFormat} 1.");
        return new OpenFolder(storage, layout, await openHistory(HistoryBackend(storage)));
    }

    /// <summary>Opens an unencrypted folder, which needs no secret.</summary>
    public static Task<OpenFolder> OpenUnencryptedAsync(IStorageBackend storage, CancellationToken ct = default) =>
        OpenAsync(storage, history => Repo.OpenWithSecretAsync(history, "", ct), ct);

    public Stream DecodePending(Stream stored, long storedSize) => Cipher is { } c ? c.Decrypt(stored, storedSize) : stored;

    public long PendingPlainSize(long storedSize) => Cipher is null ? storedSize : ContentCipher.PlainSize(storedSize) ?? -1;

    // ── Snapshots ───────────────────────────────────────────────────────────

    /// <summary>The newest snapshot of the folder (any source), or null.</summary>
    public async Task<Snapshot?> NewestSnapshotAsync(CancellationToken ct = default) =>
        (await History.ListSnapshotsAsync(ct)).LastOrDefault();

    /// <summary>Every file of a snapshot by path: what a replace or delete checks before it loses the live file.</summary>
    public async Task<Dictionary<string, TreeNode>> FilesAsync(Snapshot? snapshot, CancellationToken ct = default)
    {
        var files = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
        if (snapshot is null) return files;
        // Level by level, so that the trees of one level can be read at the same time (Repository.ParallelReads).
        List<(string Path, BlobId Tree)> level = [("", snapshot.Tree)];
        while (level.Count > 0)
        {
            var trees = await History.ReadAllAsync(level, (dir, token) => History.LoadTreeAsync(dir.Tree, token), ct);
            List<(string Path, BlobId Tree)> next = [];
            for (var i = 0; i < trees.Length; i++)
                foreach (var node in trees[i].Nodes)
                {
                    var path = level[i].Path.Length == 0 ? node.Name : $"{level[i].Path}/{node.Name}";
                    if (node.Subtree is BlobId sub) next.Add((path, sub));
                    else if (node.Type == NodeType.File) files[path] = node;
                }
            level = next;
        }
        return files;
    }

    /// <summary>
    /// Call before ASync replaces or deletes the live file at <paramref name="path"/>: when <paramref name="referenced"/> (the
    /// newest snapshot's files) still points at it (same size, and the same time or else the same file id), it is moved to the history store's
    /// <c>pending/</c> — a rename on the storage, nothing is transferred — or deleted when that content is already kept.
    /// Returns whether the live file is gone now (the caller then writes its replacement or is done deleting).
    /// </summary>
    public async Task<bool> PreserveAsync(string path, IReadOnlyDictionary<string, TreeNode> referenced, CancellationToken ct = default)
    {
        path = IsSnapshotted(path) ? StoragePath.Normalize(path) : PlainStore.CheckPath(path);
        if (!referenced.TryGetValue(path, out var node) || node.Hash is not { } hash) return false;
        if (await Live.StatAsync(path, ct) is not { IsDirectory: false } live || live.Size != node.Size) return false;
        if (!Repo.Matches(live, node))
        {
            // Another time: a copy of the storage that lost modification times, or a change made outside ASync. The content decides.
            await using var content = await Live.OpenReadAsync(path, ct: ct);
            if (await FileId.ComputeAsync(History.Keys.IdKey, content, ct) != hash) return false;
        }
        var stored = Live is EncryptedTreeBackend tree ? await tree.ToStoredAsync(path, ct: ct) : path;
        var pending = $"{HistoryPath}/{Repo.PendingPath(hash)}";
        if (History.FindContent(hash) is not null || await Storage.StatAsync(pending, ct) is not null) await Storage.DeleteAsync(stored, ct);
        else await Storage.MoveAsync(stored, pending, ct);
        return true;
    }
}
