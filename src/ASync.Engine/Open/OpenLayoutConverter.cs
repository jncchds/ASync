using System.Text.Json;
using System.Text.Json.Serialization;
using ASync.Engine.Crypto;
using ASync.Engine.Maintenance;
using ASync.Engine.Plain;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Engine.Open;

/// <summary>A conversion's progress: what it does now, and how far it is (<paramref name="Total"/> 0: not counted).</summary>
public sealed record ConvertProgress(string Step, long Done, long Total);

/// <summary>
/// <c>.async/convert.json</c>, written while a conversion runs: what it does, so that running it again continues it.
/// <paramref name="Kind"/> <c>repository</c> (to the open layout) or <c>encryption</c> (in place).
/// </summary>
/// <paramref name="Moved"/>: a repository's files are in the history store (what is at the root now is the folder's own).
public sealed record ConvertState(string Kind, bool Encrypted, string? Snapshot, DateTimeOffset Started, bool Moved = false);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(ConvertState))]
internal partial class ConvertJson : JsonSerializerContext;

/// <summary>
/// The conversion jobs of <c>docs/design/open-layout.md</c>, section 9. Both are resumable: an interrupted job is continued by
/// calling it again with the same arguments (what it is doing is in <c>.async/convert.json</c>), and every step looks at the
/// storage to see what is left. Nobody else may write to the folder meanwhile (the server pauses its devices).
/// </summary>
public static class OpenLayoutConverter
{
    public const string StatePath = ".async/convert.json";
    public const string RepositoryKind = "repository";
    public const string EncryptionKind = "encryption";

    /// <summary>
    /// The repository directories that move into the history store. <c>keys</c> is copied first and removed at the end, and
    /// <c>config</c> moves last: while it is in its old place, the repository still opens there.
    /// </summary>
    private static readonly string[] MovedDirectories = ["data", "index", "snapshots"];

    public static async Task<ConvertState?> ReadStateAsync(IStorageBackend storage, CancellationToken ct = default)
    {
        try { return JsonSerializer.Deserialize(await storage.ReadAllBytesAsync(StatePath, ct), ConvertJson.Default.ConvertState); }
        catch (StorageNotFoundException) { return null; }
    }

    /// <summary>The job's state: the one under way (<c>Resumed</c>: its locks are leftovers of its interruption), or a new one.</summary>
    private static async Task<(ConvertState State, bool Resumed)> StartAsync(IStorageBackend storage, ConvertState wanted, CancellationToken ct)
    {
        if (await ReadStateAsync(storage, ct) is { } running)
        {
            if (running.Kind != wanted.Kind) throw new InvalidOperationException($"Another conversion ({running.Kind}) is under way in this folder: finish it first.");
            return (running, true);
        }
        await storage.WriteAllBytesAsync(StatePath, JsonSerializer.SerializeToUtf8Bytes(wanted, ConvertJson.Default.ConvertState), ct);
        return (wanted, false);
    }

    /// <summary>
    /// Turns a repository-layout folder into an open-layout one: the repository moves into <c>.async/history/</c> as it is
    /// (every snapshot comes along, nothing is re-chunked), then the chosen snapshot is written out as the live tree,
    /// encrypted or not. Later runs work on the open layout and keep the converted snapshots as history.
    /// </summary>
    /// <param name="openRepository">Opens the repository where it is passed (its old place, or the history store).</param>
    /// <param name="keyFiles">The key files the folder should end with (an <see cref="KeyKind.Open"/> one for an unencrypted
    /// folder, whose other key files are removed; encrypted: its open one is). Empty: the keys stay as they are.</param>
    /// <param name="snapshotId">The snapshot that becomes the live tree; null: the newest.</param>
    public static async Task<OpenFolder> FromRepositoryAsync(IStorageBackend storage, Func<IStorageBackend, Task<Repo>> openRepository, bool encrypted,
        IReadOnlyCollection<KeyFile> keyFiles, string? snapshotId = null, IProgress<ConvertProgress>? progress = null, CancellationToken ct = default)
    {
        if (await OpenFolder.ReadLayoutAsync(storage, ct) is not null && await ReadStateAsync(storage, ct) is null)
            throw new InvalidOperationException("This folder already has the open layout.");
        var (state, resumed) = await StartAsync(storage, new ConvertState(RepositoryKind, encrypted, snapshotId, DateTimeOffset.UtcNow), ct);
        encrypted = state.Encrypted;

        // 1. The repository moves into the history store (renames on the storage).
        if (!state.Moved && await Repo.ExistsAsync(storage, ct))
        {
            var repository = await openRepository(storage);
            if (resumed) await repository.BreakLocksAsync(ct);
            await using (await repository.LockAsync(exclusive: true, "conversion to the open layout", ct))
            {
                // The key files are copied (the repository must still open here if this is interrupted), the rest moved.
                await foreach (var e in storage.ListAsync("keys", recursive: true, ct))
                    if (!e.IsDirectory) await storage.WriteAllBytesAsync($"{OpenFolder.HistoryPath}/{e.Path}", await storage.ReadAllBytesAsync(e.Path, ct), ct);
                var files = new List<string>();
                foreach (var dir in MovedDirectories)
                    await foreach (var e in storage.ListAsync(dir, recursive: true, ct))
                        if (!e.IsDirectory) files.Add(e.Path);
                long moved = 0;
                foreach (var path in files)
                {
                    progress?.Report(new ConvertProgress("Moving the repository into .async/history", moved++, files.Count + 1));
                    await storage.MoveAsync(path, $"{OpenFolder.HistoryPath}/{path}", ct);
                }
                await storage.MoveAsync("config", $"{OpenFolder.HistoryPath}/config", ct);
            }
        }
        if (!state.Moved)
        {
            foreach (var leftover in new[] { "keys", "locks" })
                await foreach (var e in storage.ListAsync(leftover, recursive: true, ct))
                    if (!e.IsDirectory) await storage.DeleteAsync(e.Path, ct);
            foreach (var dir in MovedDirectories.Append("keys").Append("locks")) await DeleteEmptyDirectoriesAsync(storage, dir, ct);
            state = state with { Moved = true };
            await storage.WriteAllBytesAsync(StatePath, JsonSerializer.SerializeToUtf8Bytes(state, ConvertJson.Default.ConvertState), ct);
        }
        var history = await openRepository(OpenFolder.HistoryBackend(storage));
        await SetKeyFilesAsync(history, keyFiles, ct);

        // 2. The chosen snapshot becomes the live tree.
        var snapshots = await history.ListSnapshotsAsync(ct);
        var snapshot = state.Snapshot is { } id
            ? snapshots.FirstOrDefault(s => s.Id == id || s.Id.StartsWith(id, StringComparison.Ordinal)) ?? throw new InvalidOperationException($"No snapshot {id}.")
            : snapshots.LastOrDefault();
        if (snapshot is not null)
        {
            await history.LoadIndexAsync(ct);
            IStorageBackend live = encrypted ? new EncryptedTreeBackend(storage, new OpenKeys(history.Keys)) : storage;
            var files = new List<(string Path, TreeNode Node)>();
            var stack = new Stack<(string Path, BlobId Tree)>([("", snapshot.Tree)]);
            while (stack.TryPop(out var dir))
                foreach (var node in (await history.LoadTreeAsync(dir.Tree, ct)).Nodes)
                {
                    var path = dir.Path.Length == 0 ? node.Name : $"{dir.Path}/{node.Name}";
                    if (node.Subtree is BlobId sub) stack.Push((path, sub));
                    else if (node.Type == NodeType.File && OpenFolder.IsSnapshotted(path)) files.Add((path, node));
                }
            long done = 0;
            foreach (var (path, node) in files)
            {
                progress?.Report(new ConvertProgress($"Writing the snapshot of {snapshot.Time:yyyy-MM-dd HH:mm} as the folder's files", done++, files.Count));
                if (await live.StatAsync(path, ct) is { IsDirectory: false } there && Repo.Matches(there, node)) continue; // written before an interruption
                await using var content = await history.OpenFileAsync(node, path, ct);
                await live.WriteAsync(path, content, DateTimeOffset.FromUnixTimeMilliseconds(node.Modified), ct);
            }
        }

        // 3. layout.json makes it an open-layout folder.
        var folder = await OpenFolder.OpenOrCreateAsync(storage, encrypted, history, ct);
        await storage.DeleteAsync(StatePath, ct);
        return folder;
    }

    /// <summary>
    /// Encrypts an unencrypted folder or decrypts an encrypted one, in place: each live file (and each version, trashed file
    /// and photo sidecar under <c>.async</c>) is written under its new name and the old one deleted. A stored name that
    /// decrypts is still to do (decrypting) or done (encrypting), so an interrupted job needs no list. Earlier versions in
    /// the history store's <c>pending/</c> are packed first; the packs are encrypted either way.
    /// Going from none to encrypted keeps the history's keys, which anyone could read while the folder was unencrypted.
    /// </summary>
    /// <param name="folder">The folder as its <c>layout.json</c> says it is now.</param>
    /// <param name="keyFiles">The key files the folder ends with: an <see cref="KeyKind.Open"/> one when decrypting; server or
    /// passphrase and recovery ones when encrypting (those already there are kept). The others are removed at the end.</param>
    public static async Task<OpenFolder> ChangeEncryptionAsync(OpenFolder folder, bool encrypt, IReadOnlyCollection<KeyFile> keyFiles,
        IProgress<ConvertProgress>? progress = null, CancellationToken ct = default)
    {
        if (keyFiles.Count == 0 || encrypt == keyFiles.Any(k => k.Kind == KeyKind.Open)) throw new ArgumentException("The key files do not fit the encryption.", nameof(keyFiles));
        var storage = folder.Storage;
        var (state, resumed) = await StartAsync(storage, new ConvertState(EncryptionKind, encrypt, null, DateTimeOffset.UtcNow), ct);
        if (state.Encrypted != encrypt) throw new InvalidOperationException("A conversion the other way is under way in this folder: finish it first.");
        var history = folder.History;
        if (resumed) await history.BreakLocksAsync(ct);
        // The new key files come first: until the end, the old ones still open the store as well.
        foreach (var keyFile in keyFiles)
            if ((await Repo.ListKeyFilesAsync(history.Backend, ct)).All(k => k.File.Kind != keyFile.Kind))
                await history.AddKeyFileAsync(keyFile, ct);

        progress?.Report(new ConvertProgress("Packing earlier versions", 0, 0));
        await foreach (var _ in history.Backend.ListAsync("pending", recursive: true, ct))
        {
            await new RepositoryMaintenance(history).PruneAsync(ct);
            break;
        }

        var tree = new EncryptedTreeBackend(storage, new OpenKeys(history.Keys));
        var files = new List<StorageEntry>();
        await foreach (var e in storage.ListAsync("", recursive: true, ct))
            if (!e.IsDirectory && EncryptedTreeBackend.IsEncrypted(e.Path)) files.Add(e);
        long done = 0;
        foreach (var e in files)
        {
            progress?.Report(new ConvertProgress(encrypt ? "Encrypting the files" : "Decrypting the files", done++, files.Count));
            var plain = await tree.ToPlainAsync(e.Path, ct);
            if (encrypt == (plain is not null)) continue; // done already (or, decrypting, a file another program put there)
            if (e.Path.StartsWith(PlainStore.Incoming + "/", StringComparison.Ordinal) || e.Name.EndsWith(".async-tmp", StringComparison.Ordinal))
            {
                await storage.DeleteAsync(e.Path, ct); // an unfinished upload
                continue;
            }
            if (encrypt)
            {
                await using (var content = await storage.OpenReadAsync(e.Path, ct: ct)) await tree.WriteAsync(e.Path, content, e.LastModified, ct);
            }
            else
            {
                await using var content = tree.Content.Decrypt(await storage.OpenReadAsync(e.Path, ct: ct), e.Size);
                await storage.WriteAsync(plain!, content, e.LastModified, ct);
            }
            await storage.DeleteAsync(e.Path, ct);
        }
        if (!encrypt)
        {
            await foreach (var e in storage.ListAsync(EncryptedTreeBackend.NamesDirectory, recursive: true, ct))
                if (!e.IsDirectory) await storage.DeleteAsync(e.Path, ct);
        }
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files)
            for (var dir = StoragePath.Parent(f.Path); dir.Length > 0 && directories.Add(dir); dir = StoragePath.Parent(dir)) { }
        foreach (var dir in directories.OrderByDescending(d => d.Length)) await storage.DeleteDirectoryIfEmptyAsync(dir, ct);

        await OpenFolder.WriteLayoutAsync(storage, folder.Layout with { Encryption = encrypt ? LayoutFile.Encrypted : LayoutFile.None }, ct);
        await SetKeyFilesAsync(history, keyFiles, ct);
        await storage.DeleteAsync(StatePath, ct);
        return await OpenFolder.OpenAsync(storage, _ => Task.FromResult(history), ct);
    }

    /// <summary>Adds the wanted key files that are missing (by kind), then removes those the encryption rules out. Empty: nothing changes.</summary>
    private static async Task SetKeyFilesAsync(Repo history, IReadOnlyCollection<KeyFile> wanted, CancellationToken ct)
    {
        if (wanted.Count == 0) return;
        var open = wanted.Any(k => k.Kind == KeyKind.Open);
        foreach (var keyFile in wanted)
            if ((await Repo.ListKeyFilesAsync(history.Backend, ct)).All(k => k.File.Kind != keyFile.Kind))
                await history.AddKeyFileAsync(keyFile, ct);
        // Unencrypted: only the open key file stays. Encrypted: every key file but the open one.
        foreach (var (id, file) in await Repo.ListKeyFilesAsync(history.Backend, ct))
            if ((file.Kind == KeyKind.Open) != open) await history.RemoveKeyFileAsync(id, ct);
    }

    /// <summary>Removes <paramref name="directory"/> and the directories under it when no file is left in them.</summary>
    private static async Task DeleteEmptyDirectoriesAsync(IStorageBackend storage, string directory, CancellationToken ct)
    {
        var subdirectories = new List<string>();
        await foreach (var e in storage.ListAsync(directory, ct: ct))
            if (e.IsDirectory) subdirectories.Add(e.Path);
        foreach (var sub in subdirectories) await DeleteEmptyDirectoriesAsync(storage, sub, ct);
        await storage.DeleteDirectoryIfEmptyAsync(directory, ct);
    }
}
