using System.Security.Cryptography;
using System.Text;
using ASync.Engine.Backup;
using ASync.Engine.Crypto;
using ASync.Engine.Maintenance;
using ASync.Engine.Open;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Tests.Engine;

/// <summary>The encrypted live tree passes the same conformance suite as every back-end.</summary>
public sealed class EncryptedLocalBackendTests : BackendConformanceTests, IDisposable
{
    private readonly TempDir _dir = new();

    protected override Task<IStorageBackend?> CreateAsync() =>
        Task.FromResult<IStorageBackend?>(new EncryptedTreeBackend(new LocalBackend(_dir.Path), new OpenKeys(RepositoryKeys.Generate())));

    public void Dispose() => _dir.Dispose();
}

public sealed class OpenLayoutTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static readonly DateTimeOffset T1 = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = new(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    private static MemoryStream Bytes(string s) => new(Encoding.UTF8.GetBytes(s));

    private static async Task<string> TextAsync(IStorageBackend backend, string path) => Encoding.UTF8.GetString(await backend.ReadAllBytesAsync(path));

    private static async Task<List<string>> ListAsync(IStorageBackend backend, string directory = "")
    {
        var result = new List<string>();
        await foreach (var e in backend.ListAsync(directory, recursive: true)) result.Add(e.Path);
        return [.. result.Order(StringComparer.Ordinal)];
    }

    private async Task<OpenFolder> NewFolderAsync(bool encrypted)
    {
        var storage = new LocalBackend(_dir.Path);
        if (!encrypted) return await OpenFolder.CreateUnencryptedAsync(storage);
        var keys = RepositoryKeys.Generate();
        return await OpenFolder.CreateAsync(storage, encrypted: true, keys, [KeyFile.ForPassphrase(keys, TestData.Passphrase, iterations: 1000)]);
    }

    private static Task<OpenFolder> ReopenAsync(OpenFolder folder) =>
        OpenFolder.OpenAsync(folder.Storage, h => Repo.OpenWithSecretAsync(h, TestData.Passphrase));

    // ── Ciphers ─────────────────────────────────────────────────────────────

    [Fact]
    public void Names_AreDeterministic_Reversible_AndLowerCaseBase32()
    {
        var keys = new OpenKeys(RepositoryKeys.Generate());
        var names = new NameCipher(keys);
        foreach (var name in new[] { "a", "Report 2026.pdf", "Ünïcødé – файл.txt", new string('x', 300) })
        {
            var stored = names.Encrypt(name);
            Assert.Equal(stored, names.Encrypt(name));
            Assert.Equal(name, names.TryDecrypt(stored));
            Assert.Matches("^[a-z2-7]+$", stored);
        }
        Assert.NotEqual(names.Encrypt("a"), new NameCipher(new OpenKeys(RepositoryKeys.Generate())).Encrypt("a"));
        Assert.Null(names.TryDecrypt("IMG_0001.jpg")); // a foreign file
        Assert.Null(names.TryDecrypt(new NameCipher(new OpenKeys(RepositoryKeys.Generate())).Encrypt("a")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(300_000)]
    public async Task Content_RoundTrips_WithSizesAndRanges(int size)
    {
        var cipher = new ContentCipher(new OpenKeys(RepositoryKeys.Generate()));
        var data = TestData.Random(size, seed: size);
        var (encrypted, fileId) = await cipher.EncryptAsync(new MemoryStream(data));
        var stored = new byte[encrypted.Length];
        encrypted.ReadExactly(stored);
        Assert.Equal(ContentCipher.CipherSize(size), stored.Length);
        Assert.Equal(size, ContentCipher.PlainSize(stored.Length));
        Assert.Equal(64, fileId.Length);

        await using var backend = new LocalBackend(_dir.Path);
        await backend.WriteAllBytesAsync("f", stored);
        await using (var all = await cipher.OpenReadAsync(backend, "f", stored.Length))
            Assert.Equal(data, await ReadAllAsync(all));
        if (size > 10)
        {
            var offset = size / 3;
            var length = Math.Min(70_000, size - offset);
            await using var part = await cipher.OpenReadAsync(backend, "f", stored.Length, offset, length);
            Assert.Equal(data.AsSpan(offset, length).ToArray(), await ReadAllAsync(part));
        }

        // The same content encrypts the same way (resumable uploads), and every change is detected.
        var (again, _) = await cipher.EncryptAsync(new MemoryStream(data));
        var second = new byte[again.Length];
        again.ReadExactly(second);
        Assert.Equal(stored, second);
        // Also from a source that only reads forward (the photo library), and any later piece of it alone (a part of a long video).
        foreach (var from in new[] { 0, stored.Length / 2, stored.Length - 1 })
        {
            await using var forward = await cipher.EncryptAsync(() => new ForwardStream(new MemoryStream(data)), size);
            forward.Position = from;
            Assert.Equal(stored[from..], await ReadAllAsync(forward));
        }
        stored[^1] ^= 1;
        await backend.WriteAllBytesAsync("f", stored);
        await Assert.ThrowsAnyAsync<CryptographicException>(async () =>
        {
            await using var s = await cipher.OpenReadAsync(backend, "f", stored.Length);
            await ReadAllAsync(s);
        });
    }

    private static async Task<byte[]> ReadAllAsync(Stream s)
    {
        using var buffer = new MemoryStream();
        await s.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    [Fact]
    public async Task EncryptedTree_HidesNamesAndContent_KeepsAsyncAndLongNames()
    {
        var folder = await NewFolderAsync(encrypted: true);
        var longName = new string('n', 150) + ".txt";
        await folder.Live.WriteAsync("Secret plans/plan.txt", Bytes("attack at dawn"), T1);
        await folder.Live.WriteAsync($"Secret plans/{longName}", Bytes("long"), T1);
        await folder.Live.WriteAsync(".async/versions/Secret plans/plan.txt~x", Bytes("old"), T1);

        var stored = await ListAsync(folder.Storage);
        Assert.DoesNotContain(stored, p => p.Contains("Secret") || p.Contains("plan") || p.Contains("nnnn"));
        Assert.Contains(stored, p => p.StartsWith(".async/versions/", StringComparison.Ordinal));
        Assert.Contains(".async/layout.json", stored);
        Assert.Contains(stored, p => p.StartsWith(EncryptedTreeBackend.NamesDirectory + "/", StringComparison.Ordinal));
        foreach (var path in stored.Where(p => !p.StartsWith(".async/", StringComparison.Ordinal)))
            Assert.DoesNotContain("attack", Encoding.UTF8.GetString(await folder.Storage.ReadAllBytesAsync(path)));

        // A foreign file (put there by another program) is not part of the tree.
        await folder.Storage.WriteAsync("IMG_0001.jpg", Bytes("photo"));

        var reopened = await ReopenAsync(folder);
        Assert.Equal([".async/versions/Secret plans/plan.txt~x", $"Secret plans/{longName}", "Secret plans/plan.txt"],
            (await ListAsync(reopened.Live)).Where(p => !p.StartsWith(".async/history", StringComparison.Ordinal)
                && !p.StartsWith(EncryptedTreeBackend.NamesDirectory, StringComparison.Ordinal) && p != OpenFolder.LayoutPath));
        Assert.Equal("attack at dawn", await TextAsync(reopened.Live, "Secret plans/plan.txt"));
        Assert.Equal("long", await TextAsync(reopened.Live, $"Secret plans/{longName}"));
        var stat = await reopened.Live.StatAsync("Secret plans/plan.txt");
        Assert.Equal(14, stat!.Size);
        Assert.Equal(T1, stat.LastModified);
    }

    // ── Folders, snapshots and history ──────────────────────────────────────

    [Fact]
    public async Task UnencryptedFolder_IsAPlainTree_AndOpensWithoutASecret()
    {
        var folder = await NewFolderAsync(encrypted: false);
        await folder.Live.WriteAsync("docs/a.txt", Bytes("hello"), T1);
        Assert.Equal("hello", await TextAsync(new LocalBackend(_dir.Path), "docs/a.txt"));
        Assert.True(File.Exists(Path.Combine(_dir.Path, "docs", "a.txt")));

        var reopened = await OpenFolder.OpenUnencryptedAsync(new LocalBackend(_dir.Path));
        Assert.False(reopened.Encrypted);
        var history = await Repo.OpenWithSecretAsync(OpenFolder.HistoryBackend(new LocalBackend(_dir.Path)), "anything");
        Assert.Equal(folder.History.Config.Id, history.Config.Id);
        Assert.Equal(RepositoryConfig.CurrentVersion, history.Config.Version);
    }

    [Fact]
    public async Task CreatingOnAnExistingTree_AdoptsIt_AndRefusesARepository()
    {
        var storage = new LocalBackend(_dir.Path);
        await storage.WriteAsync("Photos/2024/IMG_1.jpg", Bytes("one"), T1);
        var folder = await OpenFolder.CreateUnencryptedAsync(storage);
        var snapshot = await new SnapshotRunner(folder).RunAsync();
        Assert.Equal(1, snapshot.Stats.FilesNew);
        Assert.Equal("one", await TextAsync(storage, "Photos/2024/IMG_1.jpg"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => OpenFolder.CreateUnencryptedAsync(storage));

        using var other = new TempDir();
        await TestData.NewRepositoryAsync(new LocalBackend(other.Path));
        await Assert.ThrowsAsync<InvalidOperationException>(() => OpenFolder.CreateUnencryptedAsync(new LocalBackend(other.Path)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Snapshots_History_PruneAndCheck_RoundTrip(bool encrypted)
    {
        var folder = await NewFolderAsync(encrypted);
        await folder.Live.WriteAsync("a.txt", Bytes("version one of a"), T1);
        await folder.Live.WriteAsync("dir/b.txt", Bytes("b stays"), T1);
        await folder.Live.WriteAsync("dir/c.txt", Bytes("c will be deleted"), T1);
        await folder.Live.WriteAsync("same1.txt", Bytes("same"), T1);
        await folder.Live.WriteAsync("same2.txt", Bytes("same"), T1);
        var first = await new SnapshotRunner(folder).RunAsync(new SnapshotOptions { DeviceId = "d1" });
        Assert.Equal(5, first.Stats.FilesNew);
        Assert.Equal(OpenFolder.SnapshotSource, first.Source);

        // Nothing changed: no new snapshot, nothing read.
        var unchanged = await new SnapshotRunner(folder).RunAsync(new SnapshotOptions { Parent = first, SkipIfUnchanged = true });
        Assert.Equal(first.Id, unchanged.Id);
        Assert.Equal(5, unchanged.Stats.FilesUnmodified);

        // ASync replaces a.txt and deletes c.txt and both copies: the old content is moved into the history store.
        var refs = await folder.FilesAsync(first);
        Assert.True(await folder.PreserveAsync("a.txt", refs));
        await folder.Live.WriteAsync("a.txt", Bytes("version two"), T2);
        Assert.True(await folder.PreserveAsync("dir/c.txt", refs));
        Assert.True(await folder.PreserveAsync("same1.txt", refs));
        Assert.True(await folder.PreserveAsync("same2.txt", refs));
        Assert.Null(await folder.Live.StatAsync("dir/c.txt"));
        Assert.Equal(3, (await ListAsync(folder.History.Backend, "pending")).Count); // "same" is kept once
        // A file that appeared on the storage side is in the next snapshot.
        await folder.Live.WriteAsync("from-nextcloud.txt", Bytes("added elsewhere"), T2);
        var second = await new SnapshotRunner(folder).RunAsync(new SnapshotOptions { Parent = first });
        Assert.Equal(1, second.Stats.FilesNew);
        Assert.Equal(1, second.Stats.FilesChanged);

        await AssertRestoresAsync(folder, first, new() { ["a.txt"] = "version one of a", ["dir/b.txt"] = "b stays", ["dir/c.txt"] = "c will be deleted",
            ["same1.txt"] = "same", ["same2.txt"] = "same" });
        await AssertRestoresAsync(folder, second, new() { ["a.txt"] = "version two", ["dir/b.txt"] = "b stays", ["from-nextcloud.txt"] = "added elsewhere" });
        Assert.True((await new RepositoryMaintenance(folder.History).CheckAsync(1)).Ok);

        // Prune folds the pending files into packs (deduplicated) and the history still restores.
        var reopened = await ReopenAsync(folder);
        var pruned = await new RepositoryMaintenance(reopened.History).PruneAsync();
        Assert.Equal(3, pruned.Folded);
        Assert.Empty(await ListAsync(reopened.History.Backend, "pending"));
        await AssertRestoresAsync(reopened, first, new() { ["a.txt"] = "version one of a", ["dir/b.txt"] = "b stays", ["dir/c.txt"] = "c will be deleted",
            ["same1.txt"] = "same", ["same2.txt"] = "same" });
        var check = await new RepositoryMaintenance(reopened.History).CheckAsync(1);
        Assert.True(check.Ok, string.Join("; ", check.Errors));

        // Forgetting the first snapshot lets the next prune drop what only it used.
        await reopened.History.DeleteSnapshotAsync(first.Id);
        await new RepositoryMaintenance(reopened.History).PruneAsync();
        await reopened.History.LoadIndexAsync();
        Assert.Empty(reopened.History.ContentsSnapshot());
        await AssertRestoresAsync(reopened, second, new() { ["a.txt"] = "version two", ["dir/b.txt"] = "b stays", ["from-nextcloud.txt"] = "added elsewhere" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterACopyThatLostModificationTimes_TheReplacedVersion_IsStillKept_ByItsFileId(bool encrypted)
    {
        var folder = await NewFolderAsync(encrypted);
        await folder.Live.WriteAsync("a.txt", Bytes("version one"), T1);
        await folder.Live.WriteAsync("b.txt", Bytes("bbbbbbb one"), T1);
        var first = await new SnapshotRunner(folder).RunAsync();
        // The storage was copied elsewhere and back: every file has the time of the copy. b.txt was also changed outside
        // ASync, keeping its size: that one is not the snapshot's any more, and is not kept.
        var copied = T2.AddDays(3);
        foreach (var path in new[] { "a.txt", "b.txt" })
        {
            var stored = folder.Live is EncryptedTreeBackend tree ? await tree.ToStoredAsync(path) : path;
            File.SetLastWriteTimeUtc(Path.Combine(_dir.Path, stored), copied.UtcDateTime);
        }
        await folder.Live.WriteAsync("b.txt", Bytes("bbbbbbb two"), copied);
        var refs = await folder.FilesAsync(first);

        Assert.True(await folder.PreserveAsync("a.txt", refs));
        Assert.False(await folder.PreserveAsync("b.txt", refs));

        await folder.Live.WriteAsync("a.txt", Bytes("version two"), T2);
        await using var kept = await folder.History.OpenFileAsync(refs["a.txt"], "a.txt");
        Assert.Equal("version one", await new StreamReader(kept).ReadToEndAsync());
    }

    [Fact]
    public async Task AFileChangedOutsideASync_IsReportedLost()
    {
        var folder = await NewFolderAsync(encrypted: false);
        await folder.Live.WriteAsync("a.txt", Bytes("original"), T1);
        var first = await new SnapshotRunner(folder).RunAsync();
        await folder.Storage.WriteAsync("a.txt", Bytes("edited in Nextcloud"), T2); // no PreserveAsync: not ASync
        var second = await new SnapshotRunner(folder).RunAsync(new SnapshotOptions { Parent = first });
        Assert.Equal(1, second.Stats.FilesChanged);

        var check = await new RepositoryMaintenance(folder.History).CheckAsync();
        Assert.Single(check.Errors);
        Assert.Contains("a.txt", check.Errors[0]);
        using var target = new TempDir();
        var restored = await new RestoreRunner(folder.History).RunAsync(first, target.Path);
        Assert.Single(restored.Errors);
        await AssertRestoresAsync(folder, second, new() { ["a.txt"] = "edited in Nextcloud" });
    }

    [Fact]
    public async Task ExcludesAndMetaAreNotSnapshotted()
    {
        var folder = await NewFolderAsync(encrypted: false);
        await folder.Live.WriteAsync("keep.txt", Bytes("k"), T1);
        await folder.Live.WriteAsync("cache/skip.bin", Bytes("s"), T1);
        await folder.Live.WriteAsync(".async/versions/keep.txt~x", Bytes("v"), T1);
        var snapshot = await new SnapshotRunner(folder).RunAsync(new SnapshotOptions { Excludes = ["cache/"] });
        await AssertRestoresAsync(folder, snapshot, new() { ["keep.txt"] = "k" });
    }

    private static async Task AssertRestoresAsync(OpenFolder folder, Snapshot snapshot, Dictionary<string, string> expected)
    {
        using var target = new TempDir();
        var result = await new RestoreRunner(folder.History).RunAsync(snapshot, target.Path);
        Assert.Empty(result.Errors);
        var actual = TestData.ReadTree(target.Path).ToDictionary(kv => kv.Key, kv => Encoding.UTF8.GetString(kv.Value));
        Assert.Equal(expected.OrderBy(kv => kv.Key), actual.OrderBy(kv => kv.Key));
    }
}
