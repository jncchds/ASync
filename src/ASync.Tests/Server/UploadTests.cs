using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using ASync.Api.Auth;
using ASync.Api.Controllers;
using ASync.Api.Services;
using ASync.Client.Core;
using ASync.Client.Core.Sync;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Plain;
using ASync.Engine.Storage;
using ASync.Tests.Engine;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ASync.Tests.Server;

internal sealed class FakeUploadSessions(Func<int, Folder?> folders) : IUploadSessionRepository
{
    public readonly List<UploadSession> Sessions = [];

    public Task<UploadSession?> FindAsync(int folderId, Guid deviceId, string path) =>
        Task.FromResult(Sessions.FirstOrDefault(s => s.FolderId == folderId && s.DeviceId == deviceId && s.Path == path));

    public Task<UploadSession?> GetAsync(Guid id) => Task.FromResult(Sessions.FirstOrDefault(s => s.Id == id));

    public Task AddAsync(UploadSession session)
    {
        Sessions.Add(session);
        return Task.CompletedTask;
    }

    public Task SavePartAsync(UploadSessionPart part, DateTime now)
    {
        lock (Sessions) // parts of one upload arrive in parallel
        {
            var session = Sessions.Single(s => s.Id == part.SessionId);
            session.Parts.RemoveAll(p => p.Number == part.Number);
            session.Parts.Add(part);
            session.UpdatedAt = now;
        }
        return Task.CompletedTask;
    }

    public Task<bool> IsWholeAsync(Guid id)
    {
        lock (Sessions) return Task.FromResult(Sessions.FirstOrDefault(s => s.Id == id) is { } s && s.Parts.Count == s.PartCount);
    }

    public Task DeleteAsync(Guid id)
    {
        Sessions.RemoveAll(s => s.Id == id);
        return Task.CompletedTask;
    }

    public Task<List<UploadSession>> GetIdleAsync(DateTime idleSince)
    {
        var idle = Sessions.Where(s => s.UpdatedAt < idleSince).ToList();
        foreach (var s in idle) s.Folder = folders(s.FolderId);
        return Task.FromResult(idle);
    }

    public Task<List<UploadSession>> GetForFolderAsync(int folderId) => Task.FromResult(Sessions.Where(s => s.FolderId == folderId).ToList());
}

/// <summary>
/// Resumable uploads end to end in one process: the real <see cref="RemoteStorageBackend"/> talks, through a fake
/// HTTP handler, to the real <see cref="FolderStorageController"/> and <see cref="UploadService"/>, on a Local back-end
/// (behind the folder's <see cref="PrefixedBackend"/>, as in the server). The handler can break off the connection
/// after a number of parts, like a killed agent.
/// </summary>
public class UploadTests : IAsyncLifetime
{
    private const int PartSize = 5 * 1024 * 1024;
    private readonly TempDir _storage = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeFolderRepository _folders = new();
    private readonly Guid _device = Guid.NewGuid();
    private ServiceProvider _services = null!;
    private FolderBackendCache _cache = null!;
    private FakeUploadSessions _sessions = null!;
    private UploadLimits _limits = null!;
    private UploadService _uploads = null!;
    private Folder _folder = null!;
    private Gateway _gateway = null!;
    private readonly FakeUserRepository _users = new();
    private FakeUsageRepository _usage = null!;
    private UsageService _usageService = null!;
    private readonly FakeFolderChangeRepository _changes = new();
    private FolderChangeLog _changeLog = null!;
    private readonly FakeFileHashes _hashes = new();
    private FileHashes _fileHashes = null!;
    private readonly MaintenanceClaims _claims;
    private readonly ServerLog _serverLog = new(TimeProvider.System);

    public UploadTests() => _claims = new MaintenanceClaims(_clock);

    private string Root => Path.Combine(_storage.Path, "big");

    public async Task InitializeAsync()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:LocalRoots"] = _storage.Path,
            ["Uploads:PartSizeMB"] = "5",
            ["Uploads:MaxSinglePutMB"] = "40",
        }).Build();
        _services = new ServiceCollection()
            .AddSingleton<IStorageBackendRepository>(new FakeStorageBackends())
            .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<TimeProvider>(_clock)
            .AddScoped<StorageBackendService>()
            .BuildServiceProvider();
        var storage = _services.GetRequiredService<StorageBackendService>();
        var backend = (await storage.CreateAsync(1, isAdmin: true, new SaveStorageBackendRequest("disk", new LocalStorageSettings(_storage.Path)))).Value!;
        _cache = new FolderBackendCache(_services.GetRequiredService<IServiceScopeFactory>(), _clock);
        _folder = new Folder
        {
            Id = 1, UserId = 1, Name = "Big", Mode = SyncMode.TwoWay, Encryption = FolderEncryption.Transport,
            StorageBackendId = backend.Id, StorageBackend = backend, RootPath = "big",
        };
        _folder.Devices.Add(new FolderDevice { FolderId = 1, Folder = _folder, DeviceId = _device });
        _folders.Folders.Add(_folder);
        _sessions = new FakeUploadSessions(id => id == _folder.Id ? _folder : null);
        _limits = new UploadLimits(config);
        _users.Add("me");
        _usage = new FakeUsageRepository(_folders);
        _fileHashes = new FileHashes(_hashes, TimeProvider.System);
        _changeLog = new FolderChangeLog(_changes, TimeProvider.System);
        _usageService = new UsageService(_usage, _users, _folders, _services.GetRequiredService<IStorageBackendRepository>(), _cache, null!, _claims,
            new UsageOptions(config), new UsageScanSignal(), _clock, NullLogger<UsageService>.Instance);
        _uploads = new UploadService(_sessions, _limits, _cache, _clock, LoggerFactory.Create(b => b.AddProvider(new ServerLogProvider(_serverLog))).CreateLogger<UploadService>(), _usageService,
            new MemoryCache(new MemoryCacheOptions()), new EphemeralDataProtectionProvider(), _fileHashes);
        _gateway = new Gateway(this);
    }

    public async Task DisposeAsync()
    {
        await _cache.DisposeAsync();
        await _services.DisposeAsync();
        _storage.Dispose();
    }

    private RemoteStorageBackend Client()
    {
        var (key, _) = DeviceIdentity.NewKeyPair();
        var api = new AsyncApiClient("http://server", new DeviceIdentity("http://server", _device, 1, "me", "laptop", key), _gateway);
        return new RemoteStorageBackend(api, _folder.Id) { RetryDelay = TimeSpan.Zero };
    }

    private static string StagingFiles(string root) =>
        string.Join(", ", Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.async-tmp", SearchOption.AllDirectories).Select(Path.GetFileName) : []);

    [Fact]
    public async Task MirrorUpload_AdoptsATreeAlreadyOnTheStorage_ByTheGatewaysHash_WithoutUploadsOrDownloads()
    {
        // A Nextcloud tree on the storage, and the same files on the device with other times; one file differs.
        using var local = new TempDir();
        using var state = new TempDir();
        var then = new DateTime(2025, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        foreach (var (path, text) in new[] { ("docs/a.txt", "alpha"), ("docs/b.txt", "bravo"), ("c.txt", "storage's") })
        {
            var full = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
            File.SetLastWriteTimeUtc(full, then);
        }
        local.File("docs/a.txt", "alpha"u8.ToArray(), then.AddDays(2));
        local.File("docs/b.txt", "bravo"u8.ToArray(), then.AddDays(2));
        local.File("c.txt", "device's!"u8.ToArray(), then.AddDays(2)); // same size, other content

        var result = await new FolderSyncer(Client(), local.Path, state.Path,
            new SyncOptions { Mode = SyncMode.Mirror, Direction = MirrorDirection.Upload, DeviceName = "laptop" }).RunAsync();

        Assert.Equal(1, result.Uploaded); // c.txt only
        Assert.Equal("device's!", File.ReadAllText(Path.Combine(Root, "c.txt")));
        Assert.Equal(["GET hash c.txt", "GET hash docs/a.txt", "GET hash docs/b.txt"], _gateway.Calls.Where(c => c.StartsWith("GET hash")).Order());
        Assert.DoesNotContain(_gateway.Calls, c => c.StartsWith("GET file docs/"));
        Assert.DoesNotContain(_gateway.Calls, c => c.StartsWith("PUT file docs/"));
        // The next run has them as synced.
        _gateway.Calls.Clear();
        var again = await new FolderSyncer(Client(), local.Path, state.Path,
            new SyncOptions { Mode = SyncMode.Mirror, Direction = MirrorDirection.Upload, DeviceName = "laptop" }).RunAsync();
        Assert.Equal(0, again.Uploaded);
        Assert.DoesNotContain(_gateway.Calls, c => c.StartsWith("GET hash"));
    }

    [Fact]
    public async Task EveryStoredFileHasItsHash_AlsoALargeOne_AndItMovesAndGoesWithTheFile()
    {
        var client = Client();
        var store = new PlainStore(client);
        var time = new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);
        await store.PutAsync("a.txt", new MemoryStream("one"u8.ToArray()), time);
        await store.PutAsync("dir/b.txt", new MemoryStream("bee"u8.ToArray()), time);
        await using (var source = new GeneratedStream(7 * PartSize + 5, seed: 3))
        await using (var file = await Seekable(source)) await store.PutAsync("big.bin", file, time);
        Assert.Equal(["a.txt", "big.bin", "dir/b.txt"], _hashes.Paths);

        var small = (await client.RecordedAsync("a.txt"))!;
        Assert.Equal(new RecordedHash(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("one"u8)), 3, time.ToUnixTimeMilliseconds(), 0), small);
        var large = (await client.RecordedAsync("big.bin"))!;
        Assert.Equal((int)PartSize, large.PartSize);
        await using (var stored = File.OpenRead(Path.Combine(Root, "big.bin")))
            Assert.Equal(large.Sha256, Convert.ToHexStringLower(await ContentHash.ComputeAsync(stored, large.PartSize)));

        await store.PutAsync("a.txt", new MemoryStream("two"u8.ToArray()), time.AddHours(1)); // the old one becomes a version, with its hash
        var version = Assert.Single(_hashes.Paths, p => p.StartsWith(PlainStore.Versions, StringComparison.Ordinal));
        Assert.Equal(small.Sha256, (await client.RecordedAsync(version))!.Sha256);
        Assert.NotEqual(small.Sha256, (await client.RecordedAsync("a.txt"))!.Sha256);
        await client.MoveAsync("dir/b.txt", "moved/b.txt");
        Assert.Contains("moved/b.txt", _hashes.Paths);
        Assert.DoesNotContain("dir/b.txt", _hashes.Paths);
        await client.DeleteAsync("moved/b.txt");
        Assert.DoesNotContain("moved/b.txt", _hashes.Paths);
        var check = await new FileCheckService(_hashes, null!, TimeProvider.System, NullLogger<FileCheckService>.Instance)
            .RunAsync(new Folder { Id = _folder.Id, Mode = SyncMode.TwoWay, Encryption = FolderEncryption.EndToEnd, CheckReadDataPercent = 100 },
                new LocalBackend(Root));
        Assert.Equal((3, 3, 0, 0), (check.Files, check.Read, check.Recorded, check.Damaged.Count));
    }

    [Fact]
    public async Task AFileThatChangesWhileItIsSent_IsNotStoredMixed()
    {
        var content = new Changing("first"u8.ToArray(), "other"u8.ToArray());
        await Client().WriteAsync("a.txt", content);
        Assert.Equal("other", File.ReadAllText(Path.Combine(Root, "a.txt"))); // the second try: what the file is now
        Assert.Equal(2, _gateway.Calls.Count(c => c.StartsWith("PUT file")));
    }

    /// <summary>Other content from the second time it is read from the start.</summary>
    private sealed class Changing(byte[] first, byte[] then) : MemoryStream((byte[])first.Clone(), 0, first.Length, writable: true, publiclyVisible: true)
    {
        private int _starts;
        public override long Position
        {
            get => base.Position;
            set
            {
                base.Position = value;
                if (value == 0 && ++_starts == 2) then.CopyTo(GetBuffer(), 0);
            }
        }
    }

    [Fact]
    public async Task ADownloadThatIsNotWhatWasStored_IsRefused_AndTheFileOnTheDeviceStays()
    {
        var time = new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);
        await new PlainStore(Client()).PutAsync("a.txt", new MemoryStream("original"u8.ToArray()), time);
        using var local = new TempDir();
        using var state = new TempDir();
        FolderSyncer Syncer() => new(Client(), local.Path, state.Path, new SyncOptions { Mode = SyncMode.TwoWay, DeviceName = "laptop", RetryDelay = TimeSpan.Zero });
        var stored = Path.Combine(Root, "a.txt");
        File.WriteAllText(stored, "origXnal"); // the disk went bad: the same size and time
        File.SetLastWriteTimeUtc(stored, time.UtcDateTime);

        var result = await Syncer().RunAsync();
        Assert.Equal(0, result.Downloaded);
        Assert.Contains("damaged", Assert.Single(result.Errors));
        Assert.False(File.Exists(Path.Combine(local.Path, "a.txt")));

        File.WriteAllText(stored, "original");
        File.SetLastWriteTimeUtc(stored, time.UtcDateTime);
        Assert.Equal(1, (await Syncer().RunAsync()).Downloaded);
        Assert.Equal("original", File.ReadAllText(Path.Combine(local.Path, "a.txt")));
        // Changed outside ASync: another time, so the hash is of an older version and does not count.
        File.WriteAllText(stored, "in Nextcloud");
        Assert.Equal(1, (await Syncer().RunAsync()).Downloaded);
    }

    [Fact]
    public async Task TheHashCall_IsOnlyForTheFoldersDevices()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "a.txt"), "alpha");
        Task<IActionResult> Call(Guid device, string path) => new FolderStorageController(_folders, _cache, null!, _uploads, _limits, _usageService, _changeLog, _fileHashes)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AuthClaims.DeviceId, device.ToString())], "test")) },
            },
        }.Hash(_folder.Id, path, default);

        Assert.IsType<NotFoundResult>(await Call(Guid.NewGuid(), "a.txt"));
        var ok = Assert.IsType<OkObjectResult>(await Call(_device, "a.txt"));
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("alpha"u8)), ((StorageHashDto)ok.Value!).Sha256);
        Assert.IsType<NotFoundResult>(await Call(_device, "missing.txt"));
    }

    [Fact]
    public async Task LargeUpload_GoesInParts_AndContinuesAfterAnInterruption_WithoutResendingParts()
    {
        const long size = 9 * PartSize + 12345; // 10 parts, over the 32 MB threshold
        var mtime = new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

        // First run: the connection breaks off after 4 parts (the agent was killed).
        _gateway.BreakAfterParts = 4;
        var first = Client();
        await Assert.ThrowsAnyAsync<HttpRequestException>(async () =>
        {
            await using var source = new GeneratedStream(size, seed: 1);
            await using var file = await Seekable(source);
            await new PlainStore(first).PutAsync("videos/film.mkv", file, mtime, uploadKey: "abc123");
        });
        Assert.Equal(4 * PartSize, first.BytesSent);
        Assert.False(File.Exists(Path.Combine(Root, "videos/film.mkv")));
        var session = Assert.Single(_sessions.Sessions);
        Assert.Equal([0, 1, 2, 3], session.Parts.Select(p => p.Number).Order());

        // Second run (a new process): only the six missing parts are sent.
        _gateway.BreakAfterParts = null;
        _gateway.PartsReceived.Clear();
        var second = Client();
        await using (var source = new GeneratedStream(size, seed: 1))
        await using (var file = await Seekable(source))
            await new PlainStore(second).PutAsync("videos/film.mkv", file, mtime, uploadKey: "abc123");
        Assert.Equal([4, 5, 6, 7, 8, 9], _gateway.PartsReceived.Order()); // sent up to three at a time
        Assert.Equal(1, second.UploadsResumed);
        Assert.Equal(4L * PartSize, second.BytesResumed);
        Assert.Equal(size - 4L * PartSize, second.BytesSent);

        var stored = Path.Combine(Root, "videos/film.mkv");
        Assert.Equal(GeneratedStream.Hash(size, 1), await GeneratedStream.HashAsync(File.OpenRead(stored)));
        Assert.Equal(mtime.UtcDateTime, File.GetLastWriteTimeUtc(stored));
        Assert.Empty(_sessions.Sessions);
        Assert.Equal("", StagingFiles(Root));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Root, ".async/incoming")));
    }

    [Theory]
    [InlineData(FolderEncryption.None, "\"videos/film.mkv\"")]
    [InlineData(FolderEncryption.EndToEnd, "a large file with an encrypted name")]
    public async Task TheLog_NamesALargeFileByItsOwnPath_OnceItIsInPlace(FolderEncryption encryption, string named)
    {
        _folder.Encryption = encryption;
        await using (var source = new GeneratedStream(9L * PartSize, seed: 3))
        await using (var file = await Seekable(source))
            await new PlainStore(Client()).PutAsync("videos/film.mkv", file, uploadKey: "abc123");

        var lines = _serverLog.Snapshot();
        // What people see of it; the rest, with the path under .async/incoming, is for admins.
        Assert.Equal([$"Device {_device} uploaded {named} (45.0 MB) to folder 1.", $"Device {_device} is uploading a large file (45.0 MB) to folder 1."],
            lines.Where(l => !l.Internal).Select(l => l.Message));
        Assert.Equal(2, lines.Count(l => l.Internal && l.Message.Contains(".async/incoming/abc123", StringComparison.Ordinal)));
        Assert.All(lines, l => Assert.Equal((1, _device), (l.FolderId, l.DeviceId)));
    }

    [Fact]
    public async Task SmallFiles_StillGoInOnePut_AndThePutIsLimited()
    {
        var client = Client();
        await client.WriteAsync("small.txt", new MemoryStream("hello"u8.ToArray()));
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(Root, "small.txt")));
        Assert.Empty(_gateway.PartsReceived);

        // An older client sending a large file in one PUT: refused above Uploads:MaxSinglePutMB, with a clear message.
        var tooLarge = new ByteArrayContent(new byte[41 * 1024 * 1024]);
        var response = await _gateway.RawAsync(HttpMethod.Put, "file?path=old.bin", tooLarge);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("in parts", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AChangedFile_StartsOver_AndTheOldPartsAreThrownAway()
    {
        var backend = await _cache.GetAsync(_folder);
        var one = await _uploads.StartAsync(_folder, _device, backend, new StartUploadRequest("a.bin", 2 * PartSize, 1000), default);
        await _uploads.WritePartAsync(_folder, _device, backend, one.Id, 0, new MemoryStream(new byte[PartSize]), null, default);

        var same = await _uploads.StartAsync(_folder, _device, backend, new StartUploadRequest("a.bin", 2 * PartSize, 1000), default);
        Assert.Equal(one.Id, same.Id);
        Assert.Equal([0], UploadService.Dto(same).ReceivedParts);

        var changed = await _uploads.StartAsync(_folder, _device, backend, new StartUploadRequest("a.bin", 2 * PartSize, 2000), default);
        Assert.NotEqual(one.Id, changed.Id);
        Assert.Empty(changed.Parts);
        Assert.Single(_sessions.Sessions);
        Assert.Single(Directory.EnumerateFiles(Root, "*.async-tmp")); // only the new one's staging file
        await Assert.ThrowsAsync<UploadGoneException>(() =>
            _uploads.WritePartAsync(_folder, _device, backend, one.Id, 1, new MemoryStream(new byte[PartSize]), null, default));
    }

    [Fact]
    public async Task DamagedOrWrongSizedParts_AreRefused_AndNotAcknowledged()
    {
        var backend = await _cache.GetAsync(_folder);
        var s = await _uploads.StartAsync(_folder, _device, backend, new StartUploadRequest("b.bin", PartSize + 10, null), default);
        var part = TestData.Random(PartSize, seed: 2);
        var good = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(part));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _uploads.WritePartAsync(_folder, _device, backend, s.Id, 0, new MemoryStream(part), new string('0', 64), default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _uploads.WritePartAsync(_folder, _device, backend, s.Id, 0, new MemoryStream(part[..100]), null, default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _uploads.WritePartAsync(_folder, _device, backend, s.Id, 1, new MemoryStream(new byte[11]), null, default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _uploads.WritePartAsync(_folder, _device, backend, s.Id, 2, new MemoryStream(new byte[10]), null, default));
        Assert.Empty(s.Parts);

        await _uploads.WritePartAsync(_folder, _device, backend, s.Id, 0, new MemoryStream(part), good, default);
        var missing = await Assert.ThrowsAsync<ArgumentException>(() => _uploads.CompleteAsync(_folder, _device, backend, s.Id, default));
        Assert.Contains("1 of 2 parts are missing", missing.Message);
        Assert.False(File.Exists(Path.Combine(Root, "b.bin")));

        // Another device of the folder cannot touch it.
        await Assert.ThrowsAsync<UploadGoneException>(() => _uploads.CompleteAsync(_folder, Guid.NewGuid(), backend, s.Id, default));
    }

    [Fact]
    public async Task IdleUploads_AreAborted_OnTheBackEndToo()
    {
        var backend = await _cache.GetAsync(_folder);
        var s = await _uploads.StartAsync(_folder, _device, backend, new StartUploadRequest("c.bin", 2 * PartSize, null), default);
        await _uploads.WritePartAsync(_folder, _device, backend, s.Id, 0, new MemoryStream(new byte[PartSize]), null, default);
        Assert.Single(Directory.EnumerateFiles(Root, "*.async-tmp"));

        _clock.Advance(TimeSpan.FromHours(23));
        Assert.Equal(0, await _uploads.AbortIdleAsync(default));
        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await _uploads.AbortIdleAsync(default));
        Assert.Empty(_sessions.Sessions);
        Assert.Empty(Directory.EnumerateFiles(Root, "*.async-tmp"));
    }

    [Fact]
    public async Task AnUploadTheServerForgot_StartsAgainOnce()
    {
        _gateway.BreakAfterParts = 2;
        const long size = 7 * PartSize;
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Client().WriteAsync("d.bin", new MemoryStream(TestData.Random((int)size, 3))));
        // The server dropped it meanwhile (expired), but its id is what the parts are sent to: they are refused as gone,
        // and the client starts a new upload.
        var old = Assert.Single(_sessions.Sessions);
        _gateway.BreakAfterParts = null;
        _gateway.ForgetSessionBeforeNextPart = true;
        var client = Client();
        await client.WriteAsync("d.bin", new MemoryStream(TestData.Random((int)size, 3)));
        Assert.Equal(TestData.Random((int)size, 3), await File.ReadAllBytesAsync(Path.Combine(Root, "d.bin")));
        Assert.DoesNotContain(_sessions.Sessions, x => x.Id == old.Id);
    }

    [Fact]
    public async Task Parts_AreSentUpToThreeAtATime_AndTheFileIsComplete()
    {
        _gateway.PartDelay = TimeSpan.FromMilliseconds(60);
        const int size = 8 * PartSize + 777;
        var data = TestData.Random(size, seed: 11);
        var client = Client();
        var acknowledged = new List<long>();
        client.PartUploaded = (_, stored, _) => { lock (acknowledged) acknowledged.Add(stored); };
        await client.WriteAsync("pipelined.bin", new MemoryStream(data));

        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Root, "pipelined.bin")));
        Assert.InRange(_gateway.MaxInFlight, 2, 3);
        Assert.Equal(Enumerable.Range(0, 9), _gateway.PartsReceived.Order());
        Assert.Equal(size, acknowledged.Max());
        Assert.Equal(9, acknowledged.Count);
    }

    [Fact]
    public async Task APipelinedUpload_ThatBreaksOff_KeepsEveryPartThatArrived_AndResumes()
    {
        _gateway.PartDelay = TimeSpan.FromMilliseconds(30);
        _gateway.BreakAfterParts = 5;
        const int size = 9 * PartSize;
        var data = TestData.Random(size, seed: 12);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Client().WriteAsync("p.bin", new MemoryStream(data)));
        // The parts in flight when the sixth failed were let finish: all five are stored.
        Assert.Equal([0, 1, 2, 3, 4], Assert.Single(_sessions.Sessions).Parts.Select(p => p.Number).Order());

        _gateway.BreakAfterParts = null;
        _gateway.PartsReceived.Clear();
        await Client().WriteAsync("p.bin", new MemoryStream(data));
        Assert.Equal([5, 6, 7, 8], _gateway.PartsReceived.Order());
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Root, "p.bin")));
    }

    // ── Quotas in the gateway ─────────────────────────────────────────────────

    private const int MB = 1024 * 1024;

    [Fact]
    public async Task EmptyDirectories_AreRemovedThroughTheGateway_ButNotFullOnes()
    {
        var client = Client();
        await client.WriteAsync("docs/2026/plan.txt", new MemoryStream("x"u8.ToArray()));
        Directory.CreateDirectory(Path.Combine(Root, "empty"));

        await client.DeleteDirectoryIfEmptyAsync("docs/2026");
        Assert.True(File.Exists(Path.Combine(Root, "docs", "2026", "plan.txt")));
        await client.DeleteDirectoryIfEmptyAsync("empty");
        await client.DeleteDirectoryIfEmptyAsync("missing");
        Assert.False(Directory.Exists(Path.Combine(Root, "empty")));

        await client.DeleteAsync("docs/2026/plan.txt");
        await client.DeleteDirectoryIfEmptyAsync("docs/2026");
        await client.DeleteDirectoryIfEmptyAsync("docs");
        Assert.False(Directory.Exists(Path.Combine(Root, "docs")));
    }

    [Fact]
    public async Task OverQuota_NewUploadsAreRefused_ButDeletesMovesAndReadsWork()
    {
        _users.Users[0].QuotaBytes = 10 * MB;
        var client = Client();
        await client.WriteAsync("a.bin", new MemoryStream(new byte[6 * MB]));
        Assert.Equal(6 * MB, _usage.Rows[_folder.Id].PendingBytes);

        var refused = await Assert.ThrowsAsync<StorageQuotaExceededException>(() => client.WriteAsync("b.bin", new MemoryStream(new byte[6 * MB])));
        Assert.Contains("quota exceeded", refused.Message);
        Assert.Contains("6 MB of 10 MB used", refused.Message);
        Assert.False(File.Exists(Path.Combine(Root, "b.bin")));
        // Large files are refused when they start, before any part is sent.
        await Assert.ThrowsAsync<StorageQuotaExceededException>(() => client.WriteAsync("big.bin", new MemoryStream(new byte[33 * MB])));
        Assert.Empty(_gateway.PartsReceived);
        Assert.Empty(_sessions.Sessions);

        await client.MoveAsync("a.bin", "moved.bin");
        await using (var read = await client.OpenReadAsync("moved.bin"))
        {
            var copy = new MemoryStream();
            await read.CopyToAsync(copy);
            Assert.Equal(6 * MB, copy.Length);
        }
        await client.DeleteAsync("moved.bin");
        Assert.False(File.Exists(Path.Combine(Root, "moved.bin")));
        // Small files still fit.
        await client.WriteAsync("note.txt", new MemoryStream("hi"u8.ToArray()));
    }

    [Fact]
    public async Task AcceptedUploads_CountUntilTheNextScan_WhichSeesDeletions()
    {
        _users.Users[0].QuotaBytes = 10 * MB;
        var client = Client();
        await client.WriteAsync("one.bin", new MemoryStream(new byte[4 * MB]));
        await client.WriteAsync("two.bin", new MemoryStream(new byte[4 * MB]));
        await client.DeleteAsync("one.bin");
        // Deleting does not count down by itself: usage errs on the high side until the folder is listed again.
        await Assert.ThrowsAsync<StorageQuotaExceededException>(() => client.WriteAsync("three.bin", new MemoryStream(new byte[4 * MB])));

        Assert.True(await _usageService.ScanFolderAsync(_folder, default));
        var row = _usage.Rows[_folder.Id];
        Assert.Equal((4L * MB, 1L, 0L), (row.Bytes, row.Files, row.PendingBytes));
        Assert.Equal(0, row.HistoryBytes);
        Assert.NotNull(row.ScannedAt);
        await client.WriteAsync("three.bin", new MemoryStream(new byte[4 * MB]));
        Assert.Equal(4 * MB, row.PendingBytes);

        var usage = await _usageService.GetAsync(1, isAdmin: false);
        Assert.Equal(new QuotaStatusDto(8 * MB, 10 * MB, 80, QuotaState.Ok), usage.Total);
        Assert.Equal(row.ScannedAt, usage.LastScanAt);
        _users.Users[0].QuotaBytes = 8 * MB + 1;
        Assert.Equal(QuotaState.Warning, (await _usageService.GetAsync(1, false)).Total.State);
    }

    [Fact]
    public async Task AScan_CountsVersionsAndTrashSeparately()
    {
        var store = new PlainStore(Client());
        await store.PutAsync("doc.txt", new MemoryStream(new byte[1000]));
        await store.PutAsync("doc.txt", new MemoryStream(new byte[2000])); // the first goes to the versions
        await store.DeleteAsync("doc.txt"); // and the second to the trash
        Assert.True(await _usageService.ScanFolderAsync(_folder, default));
        var row = _usage.Rows[_folder.Id];
        Assert.Equal(3000, row.HistoryBytes);
        Assert.Equal(3000, row.Bytes);
    }

    [Fact]
    public async Task AScanOfAnOpenLayoutBackup_CountsItsFilesWithoutTheHistory_AndNoDataFigure()
    {
        (_folder.Mode, _folder.Layout) = (SyncMode.Backup, FolderLayout.Open);
        var client = Client();
        await client.WriteAsync("2026/12/IMG_1.HEIC", new MemoryStream(new byte[3000]));
        await client.WriteAsync("2026/12/IMG_2.HEIC", new MemoryStream(new byte[2000]));
        Directory.CreateDirectory(Path.Combine(Root, ".async", "history"));
        await File.WriteAllBytesAsync(Path.Combine(Root, ".async", "history", "config"), new byte[100]);
        Assert.True(await _usageService.ScanFolderAsync(_folder, default));
        var row = _usage.Rows[_folder.Id];
        Assert.Equal((5100L, 2L), (row.Bytes, row.Files));
        Assert.Null(row.DataBytes);
        Assert.Null(row.HistoryBytes);
    }

    [Fact]
    public async Task AScan_KeepsUploadsThatArriveWhileItRuns()
    {
        await _usage.AddPendingAsync(_folder.Id, 100, _clock.GetUtcNow().UtcDateTime);
        // The scan read 100 pending when it started; 50 more arrive before it stores its counts.
        var pendingAtStart = _usage.Rows[_folder.Id].PendingBytes;
        await _usage.AddPendingAsync(_folder.Id, 50, _clock.GetUtcNow().UtcDateTime);
        await _usage.SaveScanAsync(_folder.Id, new FolderScanResult(1000, 3, 0, null, null), pendingAtStart, _clock.GetUtcNow().UtcDateTime);
        Assert.Equal(1050, _usage.Rows[_folder.Id].Used);
    }

    [Fact]
    public async Task AResumedUpload_IsNeitherRefusedNorCountedTwice()
    {
        _users.Users[0].QuotaBytes = 40 * MB;
        _gateway.BreakAfterParts = 2;
        var data = TestData.Random(35 * MB, seed: 13);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Client().WriteAsync("r.bin", new MemoryStream(data)));
        Assert.Equal(35 * MB, _usage.Rows[_folder.Id].PendingBytes);
        _gateway.BreakAfterParts = null;
        await Client().WriteAsync("r.bin", new MemoryStream(data)); // 35 + 35 would be over 40: it is the same upload
        Assert.Equal(35 * MB, _usage.Rows[_folder.Id].PendingBytes);
    }

    [Fact]
    public async Task InABackupFolder_OnlyPacksAreHeldToTheQuota_AndAPruningDeviceMayRepack()
    {
        _folder.Mode = SyncMode.Backup;
        _users.Users[0].QuotaBytes = 1 * MB;
        await _usage.AddPendingAsync(_folder.Id, 2 * MB, _clock.GetUtcNow().UtcDateTime);
        var client = Client();
        foreach (var small in new[] { "locks/l1", "index/i1", "snapshots/s1", "keys/k1" })
            await client.WriteAsync(small, new MemoryStream(new byte[1000]));
        await Assert.ThrowsAsync<StorageQuotaExceededException>(() => client.WriteAsync("data/ab/pack1", new MemoryStream(new byte[1000])));

        Assert.True(_claims.TryClaim(_folder.Id, MaintenanceKind.Prune, _device));
        await client.WriteAsync("data/ab/pack2", new MemoryStream(new byte[1000]));
        _claims.Release(_folder.Id, MaintenanceKind.Prune, _device);
        await Assert.ThrowsAsync<StorageQuotaExceededException>(() => client.WriteAsync("data/ab/pack3", new MemoryStream(new byte[1000])));
    }

    [Fact]
    public async Task ASharedBackEnd_HoldsEachUserToItsOwnLimit()
    {
        _folder.StorageBackend!.UserId = null; // shared
        _folder.StorageArea = "alice";
        _folder.StorageBackend.UserQuotaBytes = 3 * MB;
        var client = Client();
        await client.WriteAsync("a.bin", new MemoryStream(new byte[2 * MB]));
        var refused = await Assert.ThrowsAsync<StorageQuotaExceededException>(() => client.WriteAsync("b.bin", new MemoryStream(new byte[2 * MB])));
        Assert.Contains("on \"disk\"", refused.Message);
        // Another user's folder on the same back-end does not count against this one.
        _folders.Folders.Add(new Folder { Id = 2, UserId = 2, StorageBackendId = _folder.StorageBackendId });
        await _usage.AddPendingAsync(2, 50 * MB, _clock.GetUtcNow().UtcDateTime);
        await client.WriteAsync("c.bin", new MemoryStream(new byte[1 * MB - 1]));
    }

    [Fact]
    public async Task AFolderSync_OverQuota_StopsUploadingAndSaysWhy()
    {
        _users.Users[0].QuotaBytes = 1 * MB;
        using var local = new TempDir();
        using var state = new TempDir();
        for (var i = 0; i < 5; i++) await File.WriteAllBytesAsync(Path.Combine(local.Path, $"f{i}.bin"), new byte[400 * 1024]);
        var options = new SyncOptions { Mode = SyncMode.TwoWay, DeviceName = "laptop", RetryDelay = TimeSpan.Zero };
        var result = await new FolderSyncer(Client(), local.Path, state.Path, options).RunAsync();
        Assert.False(result.Ok);
        Assert.Equal(2, result.Uploaded);
        Assert.StartsWith("Storage quota exceeded", result.Errors[0]);
        Assert.Equal("3 file(s) not uploaded: over the storage quota.", result.Errors[^1]);
        Assert.Equal(2, result.Errors.Count);
    }

    private static async Task<Stream> Seekable(Stream source)
    {
        var file = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        await source.CopyToAsync(file);
        file.Position = 0;
        return file;
    }

    /// <summary>Sign-in plus the storage gateway's routes, served by the real controller.</summary>
    private sealed class Gateway(UploadTests t) : HttpMessageHandler
    {
        public int? BreakAfterParts;
        public bool ForgetSessionBeforeNextPart;
        public readonly List<int> PartsReceived = [];
        /// <summary>How long the "server" takes to store a part, and the most parts it had at once.</summary>
        public TimeSpan PartDelay;
        public int MaxInFlight;
        /// <summary>Every storage call, as "GET file docs/a.txt".</summary>
        public readonly List<string> Calls = [];
        private int _inFlight;

        public async Task<HttpResponseMessage> RawAsync(HttpMethod method, string relative, HttpContent? content) =>
            await SendAsync(new HttpRequestMessage(method, $"http://server/api/sync/folders/{t._folder.Id}/storage/{relative}") { Content = content },
                default);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/device-auth/challenge") return Json(new DeviceChallengeDto("nonce", DateTime.UtcNow.AddMinutes(2)));
            if (path == "/api/device-auth/token") return Json(new DeviceTokenDto("token", DateTime.UtcNow.AddMinutes(15)));

            var prefix = $"/api/sync/folders/{t._folder.Id}/storage/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var route = path[prefix.Length..].Split('/');
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
            lock (Calls) Calls.Add($"{request.Method.Method} {string.Join('/', route)} {query.GetValueOrDefault("path")}");

            if (route is ["uploads", _, "parts", var n] && request.Method == HttpMethod.Put)
            {
                lock (PartsReceived)
                {
                    if (BreakAfterParts is int limit && PartsReceived.Count >= limit) throw new HttpRequestException("Connection reset (test).");
                    if (ForgetSessionBeforeNextPart)
                    {
                        ForgetSessionBeforeNextPart = false;
                        t._sessions.Sessions.Clear();
                    }
                    PartsReceived.Add(int.Parse(n));
                    MaxInFlight = Math.Max(MaxInFlight, ++_inFlight);
                }
                try
                {
                    if (PartDelay > TimeSpan.Zero) await Task.Delay(PartDelay, ct);
                    return await HandleAsync(request, route, query, ct);
                }
                finally { lock (PartsReceived) _inFlight--; }
            }
            return await HandleAsync(request, route, query, ct);
        }

        private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, string[] route,
            Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query, CancellationToken ct)
        {
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(AuthClaims.DeviceId, t._device.ToString())], "test")),
            };
            var body = request.Content is null ? new MemoryStream() : new MemoryStream(await request.Content.ReadAsByteArrayAsync(ct));
            http.Request.Body = body;
            http.Request.ContentLength = request.Content is null ? null : body.Length;
            foreach (var h in request.Headers) http.Request.Headers[h.Key] = h.Value.ToArray();
            var controller = new FolderStorageController(t._folders, t._cache, null!, t._uploads, t._limits, t._usageService, t._changeLog, t._fileHashes)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };
            var id = t._folder.Id;
            IActionResult result = (route, request.Method.Method) switch
            {
                (["stat"], "GET") => await controller.Stat(id, query["path"]!, ct),
                (["hash"], "GET") => await controller.Hash(id, query["path"]!, ct),
                (["list"], "GET") => await controller.List(id, query["dir"], query["recursive"] == "true", ct),
                (["file"], "GET") => await controller.Read(id, query["path"]!, ct),
                (["file"], "DELETE") => await controller.Delete(id, query["path"]!, ct),
                (["directory"], "DELETE") => await controller.DeleteDirectoryIfEmpty(id, query["path"]!, ct),
                (["file"], "PUT") => await controller.Write(id, query["path"]!, query.TryGetValue("mtime", out var m) ? long.Parse(m!) : null, ct),
                (["move"], "POST") => await controller.Move(id, (await request.Content!.ReadFromJsonAsync<StorageMoveRequest>(AsyncApiClient.Json, ct))!, ct),
                (["uploads"], "POST") => await controller.StartUpload(id, (await request.Content!.ReadFromJsonAsync<StartUploadRequest>(AsyncApiClient.Json, ct))!, ct),
                (["uploads", var u, "parts", var p], "PUT") => await controller.WritePart(id, Guid.Parse(u), int.Parse(p), ct),
                (["uploads", var u, "complete"], "POST") => await controller.CompleteUpload(id, Guid.Parse(u), ct),
                (["uploads", var u], "DELETE") => await controller.AbortUpload(id, Guid.Parse(u), ct),
                _ => new NotFoundResult(),
            };
            var response = result switch
            {
                ObjectResult o => o.Value is null ? new HttpResponseMessage((HttpStatusCode)(o.StatusCode ?? 200))
                    : new HttpResponseMessage((HttpStatusCode)(o.StatusCode ?? 200)) { Content = JsonContent.Create(o.Value, o.Value.GetType(), options: AsyncApiClient.Json) },
                FileStreamResult f => new HttpResponseMessage((HttpStatusCode)(http.Response.StatusCode == 0 ? 200 : http.Response.StatusCode)) { Content = new StreamContent(f.FileStream) },
                StatusCodeResult s => new HttpResponseMessage((HttpStatusCode)s.StatusCode),
                _ => throw new InvalidOperationException($"Unexpected result {result.GetType().Name}"),
            };
            foreach (var h in http.Response.Headers.Where(h => h.Key.StartsWith("X-", StringComparison.Ordinal)))
                response.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray());
            return response;
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body, body.GetType(), options: AsyncApiClient.Json) };
    }
}

/// <summary>Downloads that break off continue where they stopped, within a run and in the next one.</summary>
public class DownloadResumeTests : IDisposable
{
    private readonly TempDir _storage = new(), _local = new(), _state = new();

    public void Dispose()
    {
        foreach (var d in new[] { _storage, _local, _state }) d.Dispose();
    }

    /// <summary>Reads that stop with an error after <see cref="FailAfterBytes"/> bytes, while <see cref="Failures"/> lasts.</summary>
    private sealed class FlakyBackend(IStorageBackend inner) : IStorageBackend
    {
        public long FailAfterBytes = long.MaxValue;
        public int Failures;
        public readonly List<long> Offsets = [];

        public Task<StorageEntry?> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
        public IAsyncEnumerable<StorageEntry> ListAsync(string directory, bool recursive = false, CancellationToken ct = default) => inner.ListAsync(directory, recursive, ct);
        public async Task<Stream> OpenReadAsync(string path, long offset = 0, long? length = null, CancellationToken ct = default)
        {
            if (!PlainStore.IsMeta(path)) Offsets.Add(offset);
            var stream = await inner.OpenReadAsync(path, offset, length, ct);
            if (Failures <= 0 || PlainStore.IsMeta(path)) return stream;
            Failures--;
            return new Breaking(stream, FailAfterBytes);
        }
        public Task WriteAsync(string path, Stream content, DateTimeOffset? lastModified = null, CancellationToken ct = default) => inner.WriteAsync(path, content, lastModified, ct);
        public Task DeleteAsync(string path, CancellationToken ct = default) => inner.DeleteAsync(path, ct);
        public Task MoveAsync(string from, string to, CancellationToken ct = default) => inner.MoveAsync(from, to, ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class Breaking(Stream inner, long after) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read >= after) throw new IOException("Connection reset (test).");
            var n = inner.Read(buffer, offset, (int)Math.Min(count, after - _read));
            _read += n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task ABrokenDownload_ContinuesFromWhereItStopped()
    {
        var data = TestData.Random(3_000_000, seed: 8);
        var flaky = new FlakyBackend(new LocalBackend(_storage.Path));
        await new PlainStore(flaky).PutAsync("movie.bin", new MemoryStream(data));
        var options = new SyncOptions { Mode = SyncMode.TwoWay, DeviceName = "B", RetryDelay = TimeSpan.Zero };

        // Every attempt of the first run breaks off after another 900,000 bytes: the run fails, the partial file stays.
        flaky.FailAfterBytes = 900_000;
        flaky.Failures = 3;
        var first = await new FolderSyncer(flaky, _local.Path, _state.Path, options).RunAsync();
        Assert.False(first.Ok);
        Assert.Equal([0L, 900_000L, 1_800_000L], flaky.Offsets);
        Assert.False(File.Exists(Path.Combine(_local.Path, "movie.bin")));
        var partial = Assert.Single(Directory.GetFiles(Path.Combine(_local.Path, ".async/tmp")));
        Assert.Equal(2_700_000, new FileInfo(partial).Length);
        flaky.Offsets.Clear();

        // The next run (a new process) continues at what is on disk and fetches only the rest.
        var second = await new FolderSyncer(flaky, _local.Path, _state.Path, options).RunAsync();
        Assert.True(second.Ok, string.Join("; ", second.Errors));
        Assert.Equal(1, second.Downloaded);
        Assert.Equal(Assert.Single(flaky.Offsets), second.BytesResumed);
        Assert.Equal(2_700_000, second.BytesResumed);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(_local.Path, "movie.bin")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_local.Path, ".async/tmp")));
    }
}
