using ASync.Api.Hubs;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Storage;
using ASync.Tests.Engine;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ASync.Tests.Server;

/// <summary>
/// Users' directories on shared storage: how they are named, and moving a folder from <c>users/&lt;id&gt;</c> to <c>&lt;user name&gt;</c>:
/// nobody sees the half-moved tree, a job that broke off goes on, and nothing is written over.
/// </summary>
public sealed class FolderMoveTests : IAsyncLifetime
{
    private const int Alice = 1;
    private readonly TempDir _store = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeFolderRepository _folders = new();
    private readonly FakeUserRepository _users = new();
    private readonly FakeUserAreas _userAreas = new();
    private readonly FakePurgeJobs _jobs = new();
    private readonly FakeUploadSessions _uploads = new(_ => null);
    private readonly RecordingNotifier _notifier = new();
    private readonly FakeStorageBackends _backends = new();
    private readonly EphemeralDataProtectionProvider _dataProtection = new();
    private ServiceProvider _services = null!;
    private FolderBackendCache _cache = null!;
    private FolderLeaseService _leases = null!;
    private UserAreaService _areas = null!;
    private FolderService _folderService = null!;
    private FolderMoveService _moves = null!;
    private StorageBackend _shared = null!;

    public async Task InitializeAsync()
    {
        _users.Add("alice", isAdmin: true);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:LocalRoots"] = _store.Path }).Build();
        _services = new ServiceCollection()
            .AddSingleton<IStorageBackendRepository>(_backends).AddSingleton<IDataProtectionProvider>(_dataProtection)
            .AddSingleton<IConfiguration>(config).AddSingleton<TimeProvider>(_clock).AddScoped<StorageBackendService>()
            .BuildServiceProvider();
        _cache = new FolderBackendCache(_services.GetRequiredService<IServiceScopeFactory>(), _clock);
        _leases = new FolderLeaseService(_clock);
        _areas = new UserAreaService(_userAreas, _users);
        _folderService = new FolderService(_folders, _backends, _cache,
            new BackupRepositoryService(_folders, _cache, _dataProtection, _notifier, _clock, NullLogger<BackupRepositoryService>.Instance),
            _notifier, _clock, NullLogger<FolderService>.Instance, _areas, _jobs);
        var purges = new PurgeService(_jobs, _folders, Storage, _leases, _notifier, _clock, NullLogger<PurgeService>.Instance);
        _moves = new FolderMoveService(_folders, Storage, _areas, _cache, purges, _jobs, _uploads, new SnapshotService(_cache, _clock), _notifier, _clock,
            NullLogger<FolderMoveService>.Instance) { QuietWait = TimeSpan.FromMilliseconds(200) };
        _shared = (await Storage.CreateAsync(Alice, true, new SaveStorageBackendRequest("disk", new LocalStorageSettings(_store.Path), Shared: true,
            UserFolders: UserFolderLayout.UserId))).Value!;
    }

    public async Task DisposeAsync()
    {
        await _cache.DisposeAsync();
        await _services.DisposeAsync();
        _store.Dispose();
    }

    private StorageBackendService Storage => _services.GetRequiredService<StorageBackendService>();
    private string At(string relative) => Path.Combine(_store.Path, relative);

    private async Task<Folder> CreateAsync(string root = "docs")
    {
        var created = await _folderService.CreateAsync(Alice, new SaveFolderRequest(root, SyncMode.TwoWay, FolderEncryption.None, FolderKind.Files, _shared.Id, root), default);
        Assert.True(created.Success, created.Error);
        return created.Value!.Folder;
    }

    private Task RunAsync(Folder folder) => _moves.RunAsync(folder, _ => Task.CompletedTask, default);

    [Fact]
    public async Task AFolder_MovesToTheUserNamesDirectory_WithEverythingInIt()
    {
        var folder = await CreateAsync();
        Assert.Equal("users/1/docs", FolderMapper.StorageLocation(folder));
        var time = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        _store.File("users/1/docs/a.txt", [1], time);
        _store.File("users/1/docs/sub/b.txt", [2, 3]);
        Assert.Empty(await _areas.MoveTargetsAsync([folder]));
        Assert.False((await _moves.StartAsync(folder, default)).Success); // there already

        _shared.UserFolders = UserFolderLayout.UserName;
        Assert.Equal("alice/docs", (await _areas.MoveTargetsAsync([folder]))[folder.Id]);
        var started = await _moves.StartAsync(folder, default);
        Assert.True(started.Success, started.Error);
        var device = FolderMapper.ToDeviceDto(folder, new FolderDevice { DeviceId = Guid.NewGuid() });
        Assert.True(device.Paused);
        Assert.Null(device.Conversion); // older apps cannot read the kind
        await RunAsync(folder);

        Assert.False(ConversionService.Get(folder)!.Running);
        Assert.Equal("alice/docs", FolderMapper.StorageLocation(folder));
        Assert.Equal([1], File.ReadAllBytes(At("alice/docs/a.txt")));
        Assert.Equal(time, File.GetLastWriteTimeUtc(At("alice/docs/a.txt")));
        Assert.True(File.Exists(At("alice/docs/sub/b.txt")));
        Assert.True(File.Exists(At("alice/docs/.async/layout.json")));
        Assert.False(Directory.Exists(At("users"))); // nothing left behind
        Assert.True(await (await _cache.GetAsync(folder)).ExistsAsync("a.txt"));
        Assert.Equal(FolderEncryption.None, folder.Encryption);

        // A request that loaded the folder before the move must not write to the old place.
        var stale = new Folder { Id = folder.Id, UserId = Alice, StorageBackend = _shared, StorageBackendId = _shared.Id, StorageArea = "users/1", RootPath = "docs" };
        await Assert.ThrowsAsync<FolderMovingException>(() => _cache.GetAsync(stale));
    }

    [Fact]
    public async Task TheMove_WaitsForARunningSync_AndForStorageInUse()
    {
        var folder = await CreateAsync();
        _store.File("users/1/docs/a.txt", [1]);
        _shared.UserFolders = UserFolderLayout.UserName;
        Assert.True((await _moves.StartAsync(folder, default)).Success);

        var device = Guid.NewGuid();
        var lease = _leases.TryAcquire(folder.Id, device, out _)!;
        await RunAsync(folder);
        Assert.Contains("Waiting", ConversionService.Get(folder)!.Step);
        Assert.True(await (await _cache.GetAsync(folder)).ExistsAsync("a.txt")); // the sync can finish
        _leases.Release(folder.Id, lease.LeaseId);

        await using (await _cache.OpenDedicatedAsync(folder)) await RunAsync(folder); // a check or usage scan
        Assert.Contains("Waiting", ConversionService.Get(folder)!.Step);
        Assert.True(File.Exists(At("users/1/docs/a.txt")));

        await RunAsync(folder);
        Assert.True(File.Exists(At("alice/docs/a.txt")));
    }

    [Fact]
    public async Task AMoveThatBrokeOff_KeepsTheFolderClosed_AndGoesOn()
    {
        var folder = await CreateAsync();
        _store.File("users/1/docs/b.txt", [2]);
        _shared.UserFolders = UserFolderLayout.UserName;
        var started = (await _moves.StartAsync(folder, default)).Value!;
        // As a restart in the middle leaves it: one file there, one not yet, and nothing in memory.
        folder.ConversionJson = System.Text.Json.JsonSerializer.Serialize(started with { Moving = true }, System.Text.Json.JsonSerializerOptions.Web);
        _store.File("alice/docs/a.txt", [1]);

        await Assert.ThrowsAsync<FolderMovingException>(() => _cache.GetAsync(folder));
        await Assert.ThrowsAsync<FolderMovingException>(() => _cache.OpenDedicatedAsync(folder));
        await RunAsync(folder);

        Assert.True(File.Exists(At("alice/docs/a.txt")) && File.Exists(At("alice/docs/b.txt")));
        Assert.True(await (await _cache.GetAsync(folder)).ExistsAsync("b.txt"));
    }

    [Fact]
    public async Task AMove_IsRefused_WhenThereAreFilesAtTheTarget_OrOnPersonalStorage()
    {
        var folder = await CreateAsync();
        _shared.UserFolders = UserFolderLayout.UserName;
        _store.File("alice/docs/other.txt", [9]);
        var refused = await _moves.StartAsync(folder, default);
        Assert.False(refused.Success);
        Assert.Contains("already", refused.Error);

        var mine = (await Storage.CreateAsync(Alice, true, new SaveStorageBackendRequest("mine", new LocalStorageSettings(At("mine"))))).Value!;
        var personal = (await _folderService.CreateAsync(Alice, new SaveFolderRequest("p", SyncMode.TwoWay, FolderEncryption.None, FolderKind.Files, mine.Id, "p"), default)).Value!.Folder;
        Assert.Equal("p", FolderMapper.StorageLocation(personal));
        Assert.False((await _moves.StartAsync(personal, default)).Success);
    }

    [Fact]
    public async Task UsersNeverShareADirectory_WhateverTheirNames()
    {
        _shared.UserFolders = UserFolderLayout.UserName;
        var bob = _users.Add("bob");
        var bigBob = _users.Add("Bob");
        var users = _users.Add("users");
        Assert.Equal("bob", await _areas.ForAsync(_shared, bob.Id));
        Assert.Equal($"Bob-{bigBob.Id}", await _areas.ForAsync(_shared, bigBob.Id)); // the same directory on SMB
        Assert.Equal("bob", await _areas.ForAsync(_shared, bob.Id));

        _shared.UserFolders = UserFolderLayout.UserId;
        Assert.Equal("users/1", await _areas.ForAsync(_shared, Alice));
        _shared.UserFolders = UserFolderLayout.UserName;
        Assert.Equal($"users-{users.Id}", await _areas.ForAsync(_shared, users.Id)); // users/ holds the directories by id

        // A deleted user's directory may still hold their data.
        _users.Users.Remove(bob);
        var next = _users.Add("bob");
        next.Id = 99;
        Assert.Equal("bob-99", await _areas.ForAsync(_shared, next.Id));
    }

    [Theory]
    [InlineData("alice", "alice")]
    [InlineData("alice@example.com", "alice@example.com")]
    [InlineData("Zoë K", "Zoë K")]
    [InlineData("../../etc", "_.._etc")]
    [InlineData(".async", "async")]
    [InlineData("a/b\\c:d", "a_b_c_d")]
    [InlineData("name.", "name")]
    [InlineData("con", "_con")]
    [InlineData("...", "user-7")]
    public void AUserName_BecomesOneSafeDirectoryName(string name, string expected) => Assert.Equal(expected, UserAreaService.DirectoryName(name, 7));

    [Theory]
    [InlineData(null, UserFolderLayout.UserName)]
    [InlineData("", UserFolderLayout.UserName)]
    [InlineData("userid", UserFolderLayout.UserId)]
    [InlineData("UserName", UserFolderLayout.UserName)]
    public void TheDefaultForNewStorage_ComesFromTheEnvironment(string? value, UserFolderLayout expected)
    {
        IConfiguration Config(string? v) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:UserFolders"] = v }).Build();
        Assert.Equal(expected, ASync.Api.Options.StorageOptions.UserFolders(Config(value)));
        Assert.Throws<InvalidOperationException>(() => ASync.Api.Options.StorageOptions.UserFolders(Config("nonsense")));
    }

    [Fact]
    public async Task ANewPath_IsAnotherLocation_ANewHostNameIsNot()
    {
        Assert.True(Storage.ChangesLocation(_shared, new LocalStorageSettings(At("elsewhere"))));
        Assert.False(Storage.ChangesLocation(_shared, new LocalStorageSettings(_store.Path + "/")));
        var dav = (await Storage.CreateAsync(Alice, true, new SaveStorageBackendRequest("dav", new WebDavStorageSettings("http://old/dav/x", "u", "p")))).Value!;
        Assert.False(Storage.ChangesLocation(dav, new WebDavStorageSettings("https://new.example/dav/x/", "u", null)));
        Assert.True(Storage.ChangesLocation(dav, new WebDavStorageSettings("http://old/dav/y", "u", null)));
    }
}
