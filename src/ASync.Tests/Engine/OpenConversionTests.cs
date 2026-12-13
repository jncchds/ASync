using ASync.Engine.Backup;
using ASync.Engine.Crypto;
using ASync.Engine.Open;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Tests.Engine;

/// <summary>
/// The conversion jobs (design section 9): a repository with several snapshots becomes an open-layout folder that still
/// restores as of every date; encrypted → plain → encrypted in place; and both continue after a crash at any step.
/// </summary>
public sealed class OpenConversionTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static readonly DateTime T0 = new(2026, 1, 5, 9, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _dir.Dispose();

    private static Task<Repo> OpenRepo(IStorageBackend b) => Repo.OpenAsync(b, TestData.Passphrase);

    private static readonly byte[] ServerKey = new byte[32];

    /// <summary>As the server opens a folder whose keys a conversion is changing: with either key.</summary>
    private static async Task<Repo> OpenRepoOrServerKey(IStorageBackend b)
    {
        try { return await OpenRepo(b); }
        catch (WrongKeyException) { return await Repo.OpenAsync(b, ServerKey); }
    }

    /// <summary>A repository with three snapshots of a changing folder; the expected trees, oldest first.</summary>
    private async Task<(string Store, List<(Snapshot Snapshot, Dictionary<string, byte[]> Files)> States)> RepositoryAsync()
    {
        var store = _dir.Sub("store");
        var repo = await TestData.NewRepositoryAsync(new LocalBackend(store));
        var source = new TempDir();
        var states = new List<(Snapshot, Dictionary<string, byte[]>)>();
        source.File("a.txt", "one"u8.ToArray(), T0);
        source.File("docs/b.bin", TestData.Random(40_000, 1), T0);
        source.File("keys/my.txt", "a folder of the person's called keys"u8.ToArray(), T0);
        Snapshot? parent = null;
        for (var i = 0; i < 3; i++)
        {
            if (i == 1)
            {
                source.File("a.txt", "two"u8.ToArray(), T0.AddDays(1));
                File.Delete(Path.Combine(source.Path, "docs/b.bin"));
            }
            if (i == 2) source.File("docs/c.bin", TestData.Random(30_000, 2), T0.AddDays(2));
            parent = await new BackupRunner(repo).RunAsync(source.Path, new BackupOptions { Source = "laptop", Parent = parent });
            states.Add((parent, TestData.ReadTree(source.Path)));
        }
        source.Dispose();
        return (store, states);
    }

    private async Task AssertRestoresAsync(Repo history, List<(Snapshot Snapshot, Dictionary<string, byte[]> Files)> states)
    {
        await history.LoadIndexAsync();
        foreach (var (snapshot, files) in states)
        {
            var target = _dir.Sub("restore-" + Guid.NewGuid().ToString("N")[..6]);
            await new RestoreRunner(history).RunAsync(snapshot, target);
            var restored = TestData.ReadTree(target);
            Assert.Equal(files.Keys.Order(), restored.Keys.Order());
            foreach (var (path, bytes) in files) Assert.Equal(bytes, restored[path]);
        }
    }

    private static async Task<Dictionary<string, byte[]>> LiveTreeAsync(OpenFolder folder)
    {
        var files = new Dictionary<string, byte[]>();
        await foreach (var e in folder.Live.ListAsync("", recursive: true))
            if (!e.IsDirectory && !e.Path.StartsWith(".async/", StringComparison.Ordinal))
                files[e.Path] = await folder.Live.ReadAllBytesAsync(e.Path);
        return files;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepository_BecomesAnOpenFolder_WithTheNewestSnapshotAsItsTree_AndRestoresAsOfEveryDate(bool encrypted)
    {
        var (store, states) = await RepositoryAsync();
        var storage = new LocalBackend(store);
        var keys = (await OpenRepo(storage)).Keys;

        var folder = await OpenLayoutConverter.FromRepositoryAsync(storage, OpenRepo, encrypted, encrypted ? [] : [KeyFile.ForOpen(keys)]);

        Assert.Equal(encrypted, folder.Encrypted);
        Assert.False(File.Exists(Path.Combine(store, "config")));
        Assert.False(Directory.Exists(Path.Combine(store, "data")));
        Assert.Null(await OpenLayoutConverter.ReadStateAsync(storage));
        var live = await LiveTreeAsync(folder);
        Assert.Equal(states[^1].Files.Keys.Order(), live.Keys.Order());
        foreach (var (path, bytes) in states[^1].Files) Assert.Equal(bytes, live[path]);
        if (encrypted) Assert.False(File.Exists(Path.Combine(store, "a.txt")));
        else Assert.Equal("two"u8.ToArray(), File.ReadAllBytes(Path.Combine(store, "a.txt")));

        // Opened as the folder's devices and the server open it.
        var reopened = await OpenFolder.OpenAsync(storage, h => encrypted ? OpenRepo(h) : Repo.OpenWithSecretAsync(h, ""));
        await AssertRestoresAsync(reopened.History, states);

        // The next snapshot reads nothing: every file has the converted snapshot's size and time.
        var next = await new SnapshotRunner(reopened).RunAsync(new SnapshotOptions { Parent = states[^1].Snapshot });
        Assert.Equal((0, 0, states[^1].Files.Count), (next.Stats.FilesNew, next.Stats.FilesChanged, next.Stats.FilesUnmodified));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileWithAVeryLongName_IsConverted_ChangesEncryption_AndIsRestored(bool encrypted)
    {
        using var source = new TempDir();
        source.File("Downloads/" + TestData.LongName, "torrent"u8.ToArray(), T0);
        var storage = new LocalBackend(_dir.Sub("store"));
        var repo = await TestData.NewRepositoryAsync(storage);
        var snapshot = await new BackupRunner(repo).RunAsync(source.Path, new BackupOptions { Source = "laptop" });

        var folder = await OpenLayoutConverter.FromRepositoryAsync(storage, OpenRepo, encrypted, encrypted ? [] : [KeyFile.ForOpen(repo.Keys)]);
        Assert.Equal("torrent"u8.ToArray(), Assert.Single(await LiveTreeAsync(folder)).Value);
        folder = await OpenLayoutConverter.ChangeEncryptionAsync(folder, !encrypted,
            [encrypted ? KeyFile.ForOpen(repo.Keys) : KeyFile.ForServerKey(repo.Keys, ServerKey)]);
        Assert.Equal("Downloads/" + TestData.LongName, Assert.Single(await LiveTreeAsync(folder)).Key);

        await folder.History.LoadIndexAsync();
        var target = _dir.Sub("restored");
        Assert.Empty((await new RestoreRunner(folder.History).RunAsync(snapshot, target)).Errors);
        Assert.Equal("Downloads/" + TestData.LongName, Assert.Single(TestData.ReadTree(target)).Key);
    }

    [Fact]
    public async Task AnOlderSnapshot_CanBecomeTheTree()
    {
        var (store, states) = await RepositoryAsync();
        var storage = new LocalBackend(store);
        var folder = await OpenLayoutConverter.FromRepositoryAsync(storage, OpenRepo, encrypted: false, [], states[0].Snapshot.Id);
        var live = await LiveTreeAsync(folder);
        Assert.Equal(states[0].Files.Keys.Order(), live.Keys.Order());
    }

    [Fact]
    public async Task ARepositoryConversion_CrashingAfterAnyChange_IsFinishedByRunningItAgain()
    {
        var (store, states) = await RepositoryAsync();
        var pristine = _dir.Sub("pristine");
        MaintenanceTests.CopyDirectory(store, pristine);
        var keys = (await OpenRepo(new LocalBackend(pristine))).Keys;
        for (var budget = 0; ; budget++)
        {
            var copy = _dir.Sub($"crash-{budget}");
            MaintenanceTests.CopyDirectory(pristine, copy);
            var crashing = new MaintenanceTests.CrashingBackend(new LocalBackend(copy), budget);
            try
            {
                await OpenLayoutConverter.FromRepositoryAsync(crashing, OpenRepoOrServerKey, encrypted: true, [KeyFile.ForServerKey(keys, ServerKey)]);
                Assert.False(crashing.Crashed);
                break; // the budget covered the whole job: every crash point was tried
            }
            catch (IOException) when (crashing.Crashed) { }

            var storage = new LocalBackend(copy);
            var folder = await OpenLayoutConverter.FromRepositoryAsync(storage, OpenRepoOrServerKey, encrypted: true, [KeyFile.ForServerKey(keys, ServerKey)]);
            var live = await LiveTreeAsync(folder);
            Assert.Equal(states[^1].Files.Keys.Order(), live.Keys.Order());
            Assert.Equal(TestData.Random(30_000, 2), live["docs/c.bin"]);
            Assert.Equal("a folder of the person's called keys"u8.ToArray(), live["keys/my.txt"]);
            await AssertRestoresAsync(folder.History, states);
            Assert.True(budget < 200, "The conversion never finished.");
        }
    }

    /// <summary>An unencrypted folder with a snapshot, a later change (the earlier version pending) and a trashed file.</summary>
    private async Task<(LocalBackend Storage, OpenFolder Folder, Snapshot First)> UnencryptedFolderAsync()
    {
        var storage = new LocalBackend(_dir.Sub("open"));
        var folder = await OpenFolder.CreateUnencryptedAsync(storage);
        await folder.Live.WriteAsync("photos/one.jpg", new MemoryStream(TestData.Random(70_000, 3)), T0);
        await folder.Live.WriteAsync("notes.txt", new MemoryStream("first"u8.ToArray()), T0);
        await folder.Live.WriteAsync(".async/trash/20260101T000000Z-ab/old.txt", new MemoryStream("trashed"u8.ToArray()), T0);
        var first = await new SnapshotRunner(folder).RunAsync();
        Assert.True(await folder.PreserveAsync("notes.txt", await folder.FilesAsync(first)));
        await folder.Live.WriteAsync("notes.txt", new MemoryStream("second"u8.ToArray()), T0.AddHours(1));
        return (storage, folder, first);
    }

    private static async Task AssertContentAsync(OpenFolder folder, Snapshot first)
    {
        var live = await LiveTreeAsync(folder);
        Assert.Equal(["notes.txt", "photos/one.jpg"], live.Keys.Order());
        Assert.Equal("second"u8.ToArray(), live["notes.txt"]);
        Assert.Equal("trashed"u8.ToArray(), await folder.Live.ReadAllBytesAsync(".async/trash/20260101T000000Z-ab/old.txt"));
        await folder.History.LoadIndexAsync();
        var node = (await folder.History.LoadTreeAsync(first.Tree)).Nodes.Single(n => n.Name == "notes.txt");
        await using var earlier = await folder.History.OpenFileAsync(node, "notes.txt");
        using var buffer = new MemoryStream();
        await earlier.CopyToAsync(buffer);
        Assert.Equal("first"u8.ToArray(), buffer.ToArray());
    }

    [Fact]
    public async Task AFolder_GoesFromPlainToEncryptedAndBack_InPlace()
    {
        var (storage, folder, first) = await UnencryptedFolderAsync();
        var keys = folder.History.Keys;
        var serverKey = new byte[32];

        var encrypted = await OpenLayoutConverter.ChangeEncryptionAsync(folder, encrypt: true, [KeyFile.ForServerKey(keys, serverKey)]);

        Assert.True(encrypted.Encrypted);
        var root = storage.Root;
        Assert.False(File.Exists(Path.Combine(root, "notes.txt")));
        Assert.False(Directory.Exists(Path.Combine(root, "photos")));
        Assert.False(Directory.Exists(Path.Combine(root, ".async/trash/20260101T000000Z-ab")));
        Assert.All(await Repo.ListKeyFilesAsync(encrypted.History.Backend), k => Assert.NotEqual(KeyKind.Open, k.File.Kind));
        await Assert.ThrowsAsync<WrongKeyException>(() => Repo.OpenWithSecretAsync(OpenFolder.HistoryBackend(storage), ""));
        var reopened = await OpenFolder.OpenAsync(storage, h => Repo.OpenAsync(h, serverKey));
        await AssertContentAsync(reopened, first);

        var plain = await OpenLayoutConverter.ChangeEncryptionAsync(reopened, encrypt: false, [KeyFile.ForOpen(keys)]);

        Assert.False(plain.Encrypted);
        Assert.Equal("second"u8.ToArray(), File.ReadAllBytes(Path.Combine(root, "notes.txt")));
        Assert.False(Directory.Exists(Path.Combine(root, ".async/names")) && Directory.EnumerateFiles(Path.Combine(root, ".async/names")).Any());
        await AssertContentAsync(await OpenFolder.OpenUnencryptedAsync(storage), first);
    }

    [Fact]
    public async Task AnEncryptionChange_CrashingAfterAnyChange_IsFinishedByRunningItAgain()
    {
        var (storage, _, first) = await UnencryptedFolderAsync();
        var pristine = _dir.Sub("open-pristine");
        MaintenanceTests.CopyDirectory(storage.Root, pristine);
        var serverKey = new byte[32];
        for (var budget = 0; ; budget++)
        {
            var copy = _dir.Sub($"enc-crash-{budget}");
            MaintenanceTests.CopyDirectory(pristine, copy);
            var crashing = new MaintenanceTests.CrashingBackend(new LocalBackend(copy), budget);
            var folder = await OpenFolder.OpenUnencryptedAsync(crashing);
            KeyFile[] wanted = [KeyFile.ForServerKey(folder.History.Keys, serverKey)];
            try
            {
                await OpenLayoutConverter.ChangeEncryptionAsync(folder, encrypt: true, wanted);
                Assert.False(crashing.Crashed);
                break;
            }
            catch (IOException) when (crashing.Crashed) { }

            var again = new LocalBackend(copy);
            var opened = await OpenFolder.OpenAsync(again, h => Repo.OpenAsync(h, serverKey));
            var done = await OpenLayoutConverter.ChangeEncryptionAsync(opened, encrypt: true, wanted);
            await AssertContentAsync(await OpenFolder.OpenAsync(again, h => Repo.OpenAsync(h, serverKey)), first);
            Assert.True(done.Encrypted);
            Assert.True(budget < 200, "The conversion never finished.");
        }
    }
}
