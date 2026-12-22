using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Models;
using ASync.Engine.Backup;
using ASync.Engine.Crypto;
using ASync.Engine.Open;
using ASync.Engine.Storage;
using ASync.Tests.Engine;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ASync.Tests.Server;

/// <summary>The check of the stored files: what is damage, what is a change made outside ASync, and how it gets through all files.</summary>
public sealed class FileCheckTests : IDisposable
{
    private static readonly DateTimeOffset T1 = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly FakeFileHashes _hashes = new();
    private readonly EphemeralDataProtectionProvider _protection = new();
    private readonly Folder _folder = new() { Id = 1, Mode = SyncMode.TwoWay, Layout = FolderLayout.Open, Encryption = FolderEncryption.EndToEnd, CheckReadDataPercent = 100, RepositoryReady = true };
    private readonly LocalBackend _storage;

    public FileCheckTests() => _storage = new LocalBackend(_dir.Path);
    public void Dispose() => _dir.Dispose();

    private Task<FileCheckService.Result> CheckAsync(TimeSpan? atMost = null) =>
        new FileCheckService(_hashes, new BackupRepositoryService(new FakeFolderRepository(), null!, _protection, new RecordingNotifier(), _clock, NullLogger<BackupRepositoryService>.Instance),
            _clock, NullLogger<FileCheckService>.Instance) { MaxDuration = atMost ?? TimeSpan.FromMinutes(5) }.RunAsync(_folder, _storage);

    private Task PutAsync(string path, string text, DateTimeOffset? time = null) => _storage.WriteAsync(path, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), time ?? T1);

    [Fact]
    public async Task DamageUnderTheSameTime_IsFound_AndReportedUntilTheFileIsRightAgain()
    {
        await PutAsync("a.txt", "original");
        await PutAsync("b.txt", "whole file");
        await PutAsync("c.txt", "fine");
        Assert.Equal((3, 0, 3), (await CheckAsync()) is var first ? (first.Files, first.Read, first.Recorded) : default);
        Assert.Equal(3, (await CheckAsync()).Read);

        await PutAsync("a.txt", "origXnal");
        await PutAsync("b.txt", "whole");
        var check = await CheckAsync();
        Assert.Equal(["a.txt (encrypted name)", "b.txt (encrypted name)"], check.Damaged.Order());
        Assert.Contains("2 of 3 stored files are damaged", check.Summary);
        _folder.CheckReadDataPercent = 1; // a small sample still looks at the damaged ones
        Assert.Equal(2, (await CheckAsync()).Damaged.Count);

        await PutAsync("a.txt", "original");
        await PutAsync("b.txt", "whole file");
        Assert.Empty((await CheckAsync()).Damaged);
    }

    [Fact]
    public async Task AChangeMadeOutsideASync_IsNoDamage_NorACopyThatLostItsTimes()
    {
        await PutAsync("a.txt", "original");
        await PutAsync("b.txt", "same");
        await CheckAsync();
        await PutAsync("a.txt", "Nextclou", T1.AddDays(1));
        await PutAsync("b.txt", "same", T1.AddDays(2));
        var check = await CheckAsync();
        Assert.Empty(check.Damaged);
        Assert.Equal(1, check.Recorded);
        // Both are known under their new times now.
        await PutAsync("a.txt", "NextclXu", T1.AddDays(1));
        await PutAsync("b.txt", "sXme", T1.AddDays(2));
        Assert.Equal(2, (await CheckAsync()).Damaged.Count);
    }

    [Fact]
    public async Task ASample_TakesTheFilesNotReadForTheLongestTime_SoAFewChecksReadAll()
    {
        for (var i = 0; i < 10; i++) await PutAsync($"{i}.txt", "0123456789");
        await CheckAsync();
        _folder.CheckReadDataPercent = 20;
        for (var round = 0; round < 5; round++)
        {
            _clock.Advance(TimeSpan.FromDays(30));
            Assert.Equal(2, (await CheckAsync()).Read);
        }
        Assert.Equal(10, (await _hashes.GetAllAsync(1)).Count(h => h.CheckedAt > new DateTime(2026, 12, 2)));
    }

    [Fact]
    public async Task WhatACheckDoesNotGetTo_IsLeftForTheNextDay_AndHashesOfDeletedFilesGo()
    {
        await PutAsync("a.txt", "alpha");
        await PutAsync(".async/history/data/00/pack", "a pack is checked with the repository");
        Assert.Equal(1, (await CheckAsync(TimeSpan.Zero)).WithoutHash);
        (_folder.LastFileCheckAt, _folder.LastFileCheckOk) = (_clock.Now.UtcDateTime, true);
        Assert.Equal(1, _folder.FilesWithoutHash);
        Assert.False(MaintenanceSchedule.IsFileCheckDue(_folder, _clock.Now.UtcDateTime.AddHours(23)));
        Assert.True(MaintenanceSchedule.IsFileCheckDue(_folder, _clock.Now.UtcDateTime.AddHours(24)));
        Assert.Equal((1, 0), (await CheckAsync()) is var c ? (c.Recorded, c.WithoutHash) : default);
        Assert.False(MaintenanceSchedule.IsFileCheckDue(_folder, _clock.Now.UtcDateTime.AddHours(24)));
        Assert.Equal(["a.txt"], _hashes.Paths);
        await _storage.DeleteAsync("a.txt");
        _clock.Advance(TimeSpan.FromDays(2));
        await CheckAsync();
        Assert.Empty(_hashes.Paths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABackupFolderFromBeforeHashes_IsComparedWithItsNewestSnapshot(bool encrypted)
    {
        OpenFolder open;
        (_folder.Mode, _folder.Encryption) = (SyncMode.Backup, encrypted ? FolderEncryption.Transport : FolderEncryption.None);
        if (encrypted)
        {
            var (keys, serverKey) = (RepositoryKeys.Generate(), System.Security.Cryptography.RandomNumberGenerator.GetBytes(RepositoryKeys.KeySize));
            _folder.ProtectedRepositoryKey = _protection.CreateProtector(BackupRepositoryService.RepositoryKeyPurpose).Protect(Convert.ToBase64String(serverKey));
            open = await OpenFolder.CreateAsync(_storage, encrypted: true, keys, [KeyFile.ForServerKey(keys, serverKey)]);
        }
        else open = await OpenFolder.CreateUnencryptedAsync(_storage);
        foreach (var name in new[] { "bad.txt", "good.txt" }) await open.Live.WriteAsync(name, new MemoryStream("original"u8.ToArray()), T1);
        await new SnapshotRunner(open).RunAsync();
        // Damaged before any hash was kept.
        var stored = open.Live is EncryptedTreeBackend tree ? await tree.ToStoredAsync("bad.txt") : "bad.txt";
        var file = Path.Combine(_dir.Path, stored);
        var bytes = File.ReadAllBytes(file);
        bytes[^3] ^= 1;
        File.WriteAllBytes(file, bytes);
        File.SetLastWriteTimeUtc(file, T1.UtcDateTime);

        for (var i = 0; i < 2; i++) Assert.Equal(["bad.txt"], (await CheckAsync()).Damaged);
        Assert.Single(await _hashes.GetAllAsync(1), h => !h.Path.StartsWith(".async", StringComparison.Ordinal));
    }
}
