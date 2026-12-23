using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Backup;
using ASync.Engine.Crypto;
using ASync.Engine.Open;
using ASync.Engine.Storage;
using ASync.Tests.Engine;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Repo = ASync.Engine.Repository.Repository;

namespace ASync.Tests.Server;

/// <summary>
/// Conversion jobs on the server (design section 9): a Transport backup repository to an unencrypted open-layout folder, an
/// encrypted folder to plain and back with a new recovery key, the jobs a device runs, and what cannot be converted.
/// </summary>
public sealed class ConversionServiceTests : IAsyncDisposable
{
    private const int Alice = 1;
    private readonly TempDir _store = new();
    private readonly TempDir _source = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeFolderRepository _folders = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly EphemeralDataProtectionProvider _dataProtection = new();
    private readonly ServiceProvider _services;
    private readonly FolderBackendCache _cache;
    private readonly BackupRepositoryService _repositories;
    private readonly FolderService _folderService;
    private readonly ConversionService _conversions;
    private StorageBackend _backend = null!;

    public ConversionServiceTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:LocalRoots"] = _store.Path }).Build();
        var backends = new FakeStorageBackends();
        _services = new ServiceCollection()
            .AddSingleton<IStorageBackendRepository>(backends)
            .AddSingleton<IDataProtectionProvider>(_dataProtection)
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<TimeProvider>(_clock)
            .AddScoped<StorageBackendService>()
            .BuildServiceProvider();
        _cache = new FolderBackendCache(_services.GetRequiredService<IServiceScopeFactory>(), _clock);
        _repositories = new BackupRepositoryService(_folders, _cache, _dataProtection, _notifier, _clock, NullLogger<BackupRepositoryService>.Instance);
        _folderService = new FolderService(_folders, backends, _cache, _repositories, _notifier, _clock, NullLogger<FolderService>.Instance, FakeUserAreas.Service());
        _conversions = new ConversionService(_folders, _cache, _dataProtection, _notifier, _clock, NullLogger<ConversionService>.Instance, new FakeFileHashes());
    }

    public async ValueTask DisposeAsync()
    {
        await _cache.DisposeAsync();
        await _services.DisposeAsync();
        _store.Dispose();
        _source.Dispose();
    }

    private async Task<Folder> CreateAsync(string root, FolderEncryption encryption, string? recoveryKey = null, SyncMode mode = SyncMode.Backup)
    {
        _backend ??= (await _services.GetRequiredService<StorageBackendService>()
            .CreateAsync(Alice, isAdmin: true, new SaveStorageBackendRequest("disk", new LocalStorageSettings(_store.Path)))).Value!;
        var created = await _folderService.CreateAsync(Alice, new SaveFolderRequest("Docs", mode, encryption, FolderKind.Files, _backend.Id, root,
            RecoveryKey: recoveryKey), default);
        Assert.True(created.Success, created.Error);
        return created.Value!.Folder;
    }

    private async Task<FolderConversionDto> ConvertAsync(Folder folder, FolderEncryption to, string? expectRecovery = null)
    {
        var started = await _conversions.StartAsync(folder, new ConvertFolderRequest(to), default);
        Assert.True(started.Success, started.Error);
        Assert.True(ConversionService.Get(folder)!.Running);
        Assert.True(FolderMapper.ToDeviceDto(folder, new FolderDevice { DeviceId = Guid.NewGuid() }).Paused); // devices pause meanwhile
        await _conversions.RunAsync(folder, _ => Task.CompletedTask, default);
        var done = ConversionService.Get(folder)!;
        Assert.Null(done.Error);
        Assert.False(done.Running);
        return started.Value!.Conversion with { Step = started.Value.RecoveryKey ?? "" };
    }

    [Fact]
    public async Task AnEncryptedFolder_BecomesPlain_AndEncryptedAgain_WithANewRecoveryKey()
    {
        var folder = await CreateAsync("docs", FolderEncryption.Transport);
        await using (var root = await _cache.OpenDedicatedAsync(folder))
        {
            var open = await _repositories.OpenFolderAsync(folder, root, default);
            await open.Live.WriteAsync("report.txt", new MemoryStream("quarterly"u8.ToArray()), _clock.GetUtcNow());
            await new SnapshotRunner(open).RunAsync();
        }
        Assert.False(File.Exists(Path.Combine(_store.Path, "docs", "report.txt")));

        await ConvertAsync(folder, FolderEncryption.None);

        Assert.Equal((FolderEncryption.None, FolderLayout.Open), (folder.Encryption, folder.Layout));
        Assert.Null(folder.ProtectedRepositoryKey);
        Assert.Equal("quarterly"u8.ToArray(), File.ReadAllBytes(Path.Combine(_store.Path, "docs", "report.txt")));
        await using (var root = await _cache.OpenDedicatedAsync(folder))
            Assert.Single(await (await OpenFolder.OpenUnencryptedAsync(root)).History.ListSnapshotsAsync());

        var back = await ConvertAsync(folder, FolderEncryption.Transport);

        Assert.Equal(FolderEncryption.Transport, folder.Encryption);
        Assert.NotNull(folder.ProtectedRepositoryKey);
        Assert.False(File.Exists(Path.Combine(_store.Path, "docs", "report.txt")));
        await using (var root = await _cache.OpenDedicatedAsync(folder))
        {
            var open = await _repositories.OpenFolderAsync(folder, root, default);
            Assert.Equal("quarterly"u8.ToArray(), await open.Live.ReadAllBytesAsync("report.txt"));
            // The recovery key shown when it started opens the history without the server.
            await Repo.OpenAsync(OpenFolder.HistoryBackend(root), back.Step);
        }
    }

    [Fact]
    public async Task ABackupRepository_BecomesAnUnencryptedOpenFolder_WithItsSnapshots()
    {
        // A repository of an earlier version, taken over with its recovery key: the repository layout.
        var recovery = RecoveryKey.Generate();
        var keys = RepositoryKeys.Generate();
        var dir = _store.Sub("old");
        var repo = await Repo.InitAsync(new LocalBackend(dir), keys, [KeyFile.ForRecoveryKey(keys, recovery)]);
        _source.File("a/photo.jpg", TestData.Random(20_000, 4));
        var snapshot = await new BackupRunner(repo).RunAsync(_source.Path, new BackupOptions { Source = "laptop" });
        var folder = await CreateAsync("old", FolderEncryption.Transport, recovery);
        Assert.Equal(FolderLayout.Repository, folder.Layout);

        await ConvertAsync(folder, FolderEncryption.None);

        Assert.Equal((FolderEncryption.None, FolderLayout.Open), (folder.Encryption, folder.Layout));
        Assert.Equal(TestData.Random(20_000, 4), File.ReadAllBytes(Path.Combine(dir, "a", "photo.jpg")));
        Assert.False(File.Exists(Path.Combine(dir, "config")));
        await using var root = await _cache.OpenDedicatedAsync(folder);
        var history = (await OpenFolder.OpenUnencryptedAsync(root)).History;
        Assert.Equal(snapshot.Id, Assert.Single(await history.ListSnapshotsAsync()).Id);
    }

    [Theory]
    [InlineData(FolderLayout.Repository)]
    [InlineData(FolderLayout.Open)]
    public async Task AConversionWhoseEndCouldNotBeSaved_IsCompletedByTheNextRun(FolderLayout from)
    {
        Folder folder;
        if (from == FolderLayout.Repository)
        {
            var recovery = RecoveryKey.Generate();
            var keys = RepositoryKeys.Generate();
            var repo = await Repo.InitAsync(new LocalBackend(_store.Sub("old")), keys, [KeyFile.ForRecoveryKey(keys, recovery)]);
            _source.File("a.txt", [1, 2, 3]);
            await new BackupRunner(repo).RunAsync(_source.Path, new BackupOptions { Source = "laptop" });
            folder = await CreateAsync("old", FolderEncryption.Transport, recovery);
        }
        else folder = await CreateAsync("old", FolderEncryption.Transport);
        Assert.Equal(from, folder.Layout);
        Assert.True((await _conversions.StartAsync(folder, new ConvertFolderRequest(FolderEncryption.None), default)).Success);
        var (encryption, key, conversion) = (folder.Encryption, folder.ProtectedRepositoryKey, folder.ConversionJson);

        _folders.FailSaves = 1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _conversions.RunAsync(folder, _ => Task.CompletedTask, default));
        // The worker's next pass reads the row as it was last saved.
        (folder.Layout, folder.Encryption, folder.ProtectedRepositoryKey, folder.ConversionJson) = (from, encryption, key, conversion);
        await _conversions.RunAsync(folder, _ => Task.CompletedTask, default);

        var done = ConversionService.Get(folder)!;
        Assert.Null(done.Error);
        Assert.False(done.Running);
        Assert.Equal((FolderEncryption.None, FolderLayout.Open), (folder.Encryption, folder.Layout));
    }

    [Fact]
    public async Task EndToEndJobs_WaitForADevice_WhichReportsTheirEnd()
    {
        var folder = await CreateAsync("e2e", FolderEncryption.EndToEnd);
        folder.RepositoryReady = true;

        var started = await _conversions.StartAsync(folder, new ConvertFolderRequest(FolderEncryption.None), default);

        Assert.True(started.Success, started.Error);
        Assert.Equal(FolderConversionDto.Device, started.Value!.Conversion.RunBy);
        await _conversions.RunAsync(folder, _ => Task.CompletedTask, default); // not the server's
        Assert.True(ConversionService.Get(folder)!.Running);
        Assert.True((await _conversions.ReportAsync(folder, started.Value.Conversion with { Step = "Decrypting", Done = 3, Total = 9 })).Success);
        Assert.Equal(3, ConversionService.Get(folder)!.Done);

        Assert.True((await _conversions.ReportAsync(folder, started.Value.Conversion with { Running = false })).Success);

        Assert.Equal(FolderEncryption.None, folder.Encryption);
        Assert.False(ConversionService.Get(folder)!.Running);
    }

    [Fact]
    public async Task ATwoWayFolderOfAnEarlierVersion_WithoutLayoutFile_IsAdoptedAndEncrypted()
    {
        var folder = await CreateAsync("shared", FolderEncryption.None, mode: SyncMode.TwoWay);
        var dir = Path.Combine(_store.Path, "shared");
        Directory.Delete(Path.Combine(dir, ".async"), recursive: true); // as an earlier version left it: the plain tree only
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "plain notes");

        await ConvertAsync(folder, FolderEncryption.Transport);

        Assert.Equal((FolderEncryption.Transport, FolderLayout.Open), (folder.Encryption, folder.Layout));
        Assert.False(File.Exists(Path.Combine(dir, "notes.txt")));
        await using var root = await _cache.OpenDedicatedAsync(folder);
        Assert.Equal("plain notes"u8.ToArray(), await (await _repositories.OpenFolderAsync(folder, root, default)).Live.ReadAllBytesAsync("notes.txt"));
    }

    [Fact]
    public async Task WhatCannotBeConverted_IsRefused()
    {
        var plain = await CreateAsync("plain", FolderEncryption.None, mode: SyncMode.TwoWay);
        Assert.False((await _conversions.StartAsync(plain, new ConvertFolderRequest(FolderEncryption.None), default)).Success); // as it is
        var encrypted = await CreateAsync("enc", FolderEncryption.Transport);
        Assert.False((await _conversions.StartAsync(encrypted, new ConvertFolderRequest(FolderEncryption.EndToEnd), default)).Success); // via none
        Assert.True((await _conversions.StartAsync(encrypted, new ConvertFolderRequest(FolderEncryption.None), default)).Success);
        Assert.False((await _conversions.StartAsync(encrypted, new ConvertFolderRequest(FolderEncryption.None), default)).Success); // under way
    }
}
