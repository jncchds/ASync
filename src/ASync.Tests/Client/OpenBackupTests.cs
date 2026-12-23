using System.Text;
using ASync.Client.Core.Documents;
using ASync.Client.Core.Sync;
using ASync.Contracts;
using ASync.Engine.Backup;
using ASync.Engine.Crypto;
using ASync.Engine.Local;
using ASync.Engine.Maintenance;
using ASync.Engine.Open;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using ASync.Tests.Engine;

namespace ASync.Tests.Client;

/// <summary>Open-layout Backup runs on a device: the stored tree is the device's folder, and snapshots keep its history.</summary>
public sealed class OpenBackupTests : IDisposable
{
    private readonly TempDir _local = new();
    private readonly TempDir _storage = new();
    private readonly TempDir _state = new();
    private static readonly Guid Device = Guid.CreateVersion7();
    private static readonly DateTime T0 = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        _local.Dispose();
        _storage.Dispose();
        _state.Dispose();
    }

    private static DeviceFolderDto Folder(FolderEncryption encryption) => new(
        26, "Docs", SyncMode.Backup, encryption, FolderKind.Files, 60, ["*.tmp"], new RetentionDto(0, 0, 0, 0, 0, 0, null), 30, 30, 1,
        true, "", null, false, Layout: FolderLayout.Open);

    private async Task<OpenFolder> CreateAsync(bool encrypted)
    {
        var storage = new LocalBackend(_storage.Path);
        if (!encrypted) return await OpenFolder.CreateUnencryptedAsync(storage);
        var keys = RepositoryKeys.Generate();
        return await OpenFolder.CreateAsync(storage, true, keys, [KeyFile.ForServerKey(keys, new byte[32])]);
    }

    private Task<OpenBackupJob.Result> RunAsync(OpenFolder open, bool encrypted) =>
        new OpenBackupJob(open, Folder(encrypted ? FolderEncryption.Transport : FolderEncryption.None), Device, "Laptop",
            new FileSystemTree(_local.Path), _state.Path).RunAsync();

    [Fact]
    public async Task AFileThatBecameADirectory_IsReplaced_ThoughNewFilesGoFirst()
    {
        var open = await CreateAsync(false);
        _local.File("a", System.Text.Encoding.UTF8.GetBytes("file"), T0);
        await RunAsync(open, false);
        File.Delete(Path.Combine(_local.Path, "a"));
        _local.File("a/x", System.Text.Encoding.UTF8.GetBytes("in a directory now"), T0);
        _local.File("new", System.Text.Encoding.UTF8.GetBytes("new"), T0);

        var run = await RunAsync(open, false);

        Assert.Empty(run.Sync.Errors);
        Assert.Equal(["a/x", "new"], (await open.FilesAsync(run.Backup.Snapshot)).Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASnapshotFile_IsReadAtAnyOffset_FromTheLiveTree_ThePendingStore_AndThePacks(bool encrypted)
    {
        var open = await CreateAsync(encrypted);
        var first = TestData.Random(300_000, seed: 31);
        _local.File("big.bin", first, T0);
        var snapshot = (await RunAsync(open, encrypted)).Backup.Snapshot;

        async Task AssertReadsAsync()
        {
            var node = (await open.History.LoadTreeAsync(snapshot.Tree)).Nodes.Single(n => n.Name == "big.bin");
            Assert.Null(node.Content);
            await using var reader = new SnapshotRangeReader(open.History, node, path: "big.bin");
            Assert.Equal(first.Length, reader.Length);
            foreach (var (offset, length) in new[] { (100_000L, 50_000), (10L, 1_000), (299_990L, 100) })
            {
                var buffer = new byte[length];
                var n = await reader.ReadAtAsync(offset, buffer);
                var expected = first.AsSpan((int)offset, (int)Math.Min(length, first.Length - offset));
                Assert.Equal(expected.ToArray(), buffer.AsSpan(0, n).ToArray());
            }
        }

        await AssertReadsAsync(); // the live file
        _local.File("big.bin", TestData.Random(300_000, seed: 32), T0.AddMinutes(1));
        await RunAsync(open, encrypted);
        await AssertReadsAsync(); // the replaced version, kept in the history store
        await new RepositoryMaintenance(open.History).PruneAsync();
        await open.History.LoadIndexAsync();
        await AssertReadsAsync(); // packed by the prune
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backups_KeepTheTree_History_AndFilesFromElsewhere(bool encrypted)
    {
        var open = await CreateAsync(encrypted);
        _local.File("a.txt", "first a"u8.ToArray(), T0);
        _local.File("dir/b.txt", "b"u8.ToArray(), T0);
        _local.File("skip.tmp", "x"u8.ToArray(), T0);
        var first = await RunAsync(open, encrypted);
        Assert.Equal(2, first.Sync.Uploaded);
        Assert.Equal(2, first.Backup.Snapshot.Stats.FilesNew);
        if (!encrypted) Assert.Equal("first a", File.ReadAllText(Path.Combine(_storage.Path, "a.txt"))); // the stored tree is the folder

        // Nothing changed: no new snapshot.
        Assert.True((await RunAsync(open, encrypted)).Backup.Unchanged);

        // Change one, delete one, and a file appears on the storage side.
        _local.File("a.txt", "second a, longer"u8.ToArray(), T0.AddMinutes(1));
        File.Delete(Path.Combine(_local.Path, "dir", "b.txt"));
        await open.Live.WriteAsync("from-nextcloud.txt", new MemoryStream("elsewhere"u8.ToArray()), T0);
        var second = await RunAsync(open, encrypted);
        Assert.Equal(1, second.Sync.Uploaded);
        Assert.Equal(1, second.Sync.DeletedRemote);
        Assert.Null(await open.Live.StatAsync("dir/b.txt"));
        Assert.NotNull(await open.Live.StatAsync("from-nextcloud.txt")); // a backup never deletes what others put there

        await AssertRestoresAsync(open, first.Backup.Snapshot, new() { ["a.txt"] = "first a", ["dir/b.txt"] = "b" });
        await AssertRestoresAsync(open, second.Backup.Snapshot, new() { ["a.txt"] = "second a, longer", ["from-nextcloud.txt"] = "elsewhere" });
        await new RepositoryMaintenance(open.History).PruneAsync();
        await AssertRestoresAsync(open, first.Backup.Snapshot, new() { ["a.txt"] = "first a", ["dir/b.txt"] = "b" });
        var check = await new RepositoryMaintenance(open.History).CheckAsync(1);
        Assert.True(check.Ok, string.Join("; ", check.Errors));
    }

    [Fact]
    public async Task AdoptingATree_UploadsOnlyWhatDiffers()
    {
        var storage = new LocalBackend(_storage.Path);
        await storage.WriteAsync("same.txt", new MemoryStream("same"u8.ToArray()), new DateTimeOffset(T0));
        await storage.WriteAsync("same-content.txt", new MemoryStream("abc"u8.ToArray()), new DateTimeOffset(T0.AddDays(-1))); // copied by Nextcloud: another time
        await storage.WriteAsync("differs.txt", new MemoryStream("old!"u8.ToArray()), new DateTimeOffset(T0.AddDays(-2))); // same size, other time and content
        var open = await OpenFolder.CreateUnencryptedAsync(storage);
        _local.File("same.txt", "same"u8.ToArray(), T0);
        _local.File("same-content.txt", "abc"u8.ToArray(), T0);
        _local.File("differs.txt", "new!"u8.ToArray(), T0);

        var run = await RunAsync(open, encrypted: false);
        Assert.Equal(1, run.Sync.Uploaded);
        Assert.Equal("new!", Encoding.UTF8.GetString(await storage.ReadAllBytesAsync("differs.txt")));
        Assert.Equal(3, run.Backup.Snapshot.Stats.FilesNew);
    }

    private static async Task AssertRestoresAsync(OpenFolder open, ASync.Engine.Repository.Snapshot snapshot, Dictionary<string, string> expected)
    {
        using var target = new TempDir();
        var result = await new RestoreRunner(open.History).RunAsync(snapshot, target.Path);
        Assert.Empty(result.Errors);
        var actual = TestData.ReadTree(target.Path).ToDictionary(kv => kv.Key, kv => Encoding.UTF8.GetString(kv.Value));
        Assert.Equal(expected.OrderBy(kv => kv.Key), actual.OrderBy(kv => kv.Key));
    }
}
