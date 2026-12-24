using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ASync.Client.Core;
using ASync.Client.Core.Sync;
using ASync.Contracts;
using ASync.Engine.Storage;
using ASync.Infrastructure.Data;
using ASync.Tests.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ASync.Tests.Api;

/// <summary>
/// Uploads the phone's system sends with a ticket instead of a sign-in, through the real server: the client's hand-off
/// (<see cref="GatewayHandOff"/>) with a fake system, then the request iOS would send. What a ticket allows, and what it does not.
/// </summary>
[Trait("Category", "Api")]
public class ApiTicketUploadTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    private const string NoPostgres = "Set ASYNC_TEST_POSTGRES.";

    /// <summary>Takes everything; <see cref="SendAsync"/> is what iOS does with it.</summary>
    private sealed class FakeSystem(string spool) : ISystemUploads
    {
        public List<SystemUpload> Queued { get; } = [];
        public List<HandedUpload> Files { get; } = [];
        public string SpoolDirectory => spool;
        public long Space { get; init; } = 1_000_000;
        public (int Files, long Bytes) Room() => (10 - Queued.Count, Space - Queued.Sum(q => q.BodySize)) is (> 0, > 0) room ? room : (0, 0);
        public bool HasRoom => Queued.Count == 0;
        public bool IsBusy => Queued.Count > 0;
        public bool IsPaused => false;
        public IReadOnlyCollection<int> PartsOf(int folderId, OfferedUpload file) =>
            [.. Queued.Where(q => q.Path == file.Path && q.Modified == file.Modified).Select(q => q.Part).OfType<int>()];
        public IReadOnlyCollection<HandedUpload> Of(int folderId) => Files;
        public void Recorded(int folderId, IReadOnlyCollection<string> paths) => Files.RemoveAll(f => paths.Contains(f.Path));
        public void Cancel(int? folderId) { }

        public bool Enqueue(SystemUpload upload)
        {
            Queued.Add(upload);
            Files.RemoveAll(f => f.Path == upload.Path);
            Files.Add(new HandedUpload(upload.Path, upload.Size, upload.Modified, false, upload.Part is not null));
            return true;
        }

        public async Task<HttpStatusCode> SendAsync(HttpClient http, SystemUpload u)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, u.Url) { Content = new ByteArrayContent(await File.ReadAllBytesAsync(u.Body)) };
            request.Headers.Add(UploadTicketsDto.Header, u.Ticket);
            using var response = await http.SendAsync(request);
            if (response.IsSuccessStatusCode && Files.FindIndex(f => f.Path == u.Path) is >= 0 and var i) Files[i] = Files[i] with { Done = true };
            return response.StatusCode;
        }
    }

    private async Task<(FolderDto Folder, AsyncApiClient Device, DeviceIdentity Identity, string Source)> SetUpAsync(TempDir work, string name, FolderEncryption encryption, SyncMode mode = SyncMode.Backup)
    {
        var source = Directory.CreateDirectory(Path.Combine(work.Path, "source")).FullName;
        var folder = await world.PostAsync<FolderDto>("api/folders",
            new SaveFolderRequest(name, mode, encryption, FolderKind.Files, world.AliceBackend, name), world.AliceToken);
        var code = await world.PostAsync<EnrollmentCreatedDto>("api/devices/enrollments", new CreateEnrollmentRequest(), world.AliceToken);
        var device = new AsyncApiClient(world.Server.Server.BaseAddress.ToString(), handler: world.Server.Server.CreateHandler());
        var identity = await device.EnrollAsync(code.Code, name + "-phone", DevicePlatform.Linux);
        using var attach = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken, new AttachDeviceRequest(identity.DeviceId, source));
        Assert.True(attach.IsSuccessStatusCode, await attach.Content.ReadAsStringAsync());
        return (folder, device, identity, source);
    }

    [SkippableTheory]
    [InlineData(FolderEncryption.None)]
    [InlineData(FolderEncryption.Transport)]
    public async Task FilesLeftToTheSystem_ArriveWithTheirTickets_AndTheNextRunTakesThemForUploaded(FolderEncryption encryption)
    {
        Skip.If(ApiWorld.Connection is null, NoPostgres);
        using var work = new TempDir();
        var (folder, device, identity, source) = await SetUpAsync(work, $"handed-{encryption}", encryption);
        using var _ = device;
        var content = RandomNumberGenerator.GetBytes(150_000);
        File.WriteAllBytes(Path.Combine(source, "a photo – ünï.jpg"), content);
        File.WriteAllText(Path.Combine(source, "b.txt"), "b");
        var system = new FakeSystem(Path.Combine(work.Path, "spool"));
        var deviceFolder = (await device.GetFoldersAsync()).Single(f => f.FolderId == folder.Id);

        async Task<OpenBackupJob.Result> RunAsync()
        {
            var open = await RepositoryAccess.OpenFolderAsync(device, new FileClientStore(Path.Combine(work.Path, "client")), deviceFolder, new RemoteStorageBackend(device, folder.Id));
            return await new OpenBackupJob(open, deviceFolder, identity.DeviceId, "phone", new ASync.Engine.Local.FileSystemTree(source), Path.Combine(work.Path, "state"))
                { HandOff = new GatewayHandOff(device, folder.Id, open.Live, system, unmeteredOnly: true) }.RunAsync();
        }

        var first = await RunAsync();
        Assert.Equal((0, 2), (first.Sync.Uploaded, first.Sync.HandedOff));
        Assert.All(system.Queued, u => Assert.True(u.UnmeteredOnly));
        Assert.Equal(2, Directory.GetFiles(system.SpoolDirectory).Length); // the bodies, and nothing left of making them
        if (encryption != FolderEncryption.None) Assert.NotEqual(content, File.ReadAllBytes(system.Queued[0].Body));

        foreach (var u in system.Queued) Assert.Equal(HttpStatusCode.NoContent, await system.SendAsync(world.Client, u));
        foreach (var u in system.Queued) Assert.Equal(HttpStatusCode.NoContent, await system.SendAsync(world.Client, u)); // iOS may send one twice

        var second = await RunAsync();
        Assert.Equal((2, 0), (second.Sync.Uploaded, second.Sync.HandedOff));
        Assert.Empty(second.Sync.Errors);
        Assert.Empty(system.Files);
        var check = await RepositoryAccess.OpenFolderAsync(device, new FileClientStore(Path.Combine(work.Path, "client")), deviceFolder, new RemoteStorageBackend(device, folder.Id));
        Assert.Equal(content, await check.Live.ReadAllBytesAsync("a photo – ünï.jpg"));
    }

    [SkippableTheory]
    [InlineData(SyncMode.Backup, FolderEncryption.None)]
    [InlineData(SyncMode.Backup, FolderEncryption.Transport)]
    [InlineData(SyncMode.TwoWay, FolderEncryption.Transport)]
    public async Task AFileLargerThanAllTheRoomThereIs_ArrivesInParts_OverSeveralRuns(SyncMode mode, FolderEncryption encryption)
    {
        Skip.If(ApiWorld.Connection is null, NoPostgres);
        const int part = 5 * 1024 * 1024;
        using var work = new TempDir();
        var (folder, device, identity, source) = await SetUpAsync(work, $"parts-{mode}-{encryption}", encryption, mode);
        using var _ = device;
        var video = RandomNumberGenerator.GetBytes(5 * part + 12_345); // with its encryption 6 parts
        File.WriteAllBytes(Path.Combine(source, "video.mov"), video);
        File.WriteAllText(Path.Combine(source, "after.txt"), "small");
        var system = new FakeSystem(Path.Combine(work.Path, "spool")) { Space = 4 * part + 100 }; // four parts at a time: nothing comes after the video
        var deviceFolder = (await device.GetFoldersAsync()).Single(f => f.FolderId == folder.Id);
        var opened = 0;

        async Task<(SyncResult Sync, IStorageBackend Live)> RunAsync()
        {
            var open = await RepositoryAccess.OpenFolderAsync(device, new FileClientStore(Path.Combine(work.Path, "client")), deviceFolder, new RemoteStorageBackend(device, folder.Id));
            var handOff = new GatewayHandOff(device, folder.Id, open.Live, system, unmeteredOnly: false) { PartsAbove = part, PartSize = part };
            opened++;
            if (mode == SyncMode.Backup)
                return ((await new OpenBackupJob(open, deviceFolder, identity.DeviceId, "phone", new ASync.Engine.Local.FileSystemTree(source), Path.Combine(work.Path, "state"))
                    { HandOff = handOff }.RunAsync()).Sync, open.Live);
            var sync = await new FolderSyncer(open.Live, new ASync.Engine.Local.FileSystemTree(source), Path.Combine(work.Path, "state"),
                new SyncOptions { Mode = mode, DeviceName = "phone", HandOff = handOff }).RunAsync();
            return (sync, open.Live);
        }

        var sent = new List<int>();
        for (var run = 0; run < 10; run++)
        {
            var (sync, live) = await RunAsync();
            Assert.Empty(sync.Errors);
            if (system.Queued.Count == 0)
            {
                Assert.Equal(video, await live.ReadAllBytesAsync("video.mov"));
                Assert.Equal("small"u8.ToArray(), await live.ReadAllBytesAsync("after.txt"));
                Assert.Equal((0, 0), (sync.HandedOff, sync.Conflicts));
                break;
            }
            Assert.Null(await live.StatAsync("video.mov")); // nothing half there
            Assert.Contains("video.mov", sync.Pending);
            Assert.True(new DirectoryInfo(system.SpoolDirectory).GetFiles().Sum(f => f.Length) <= system.Space);
            foreach (var u in system.Queued.ToList())
            {
                var status = await system.SendAsync(world.Client, u);
                if (u.Part is { } number)
                {
                    sent.Add(number);
                    Assert.Equal(status, sent.Count == 6 ? HttpStatusCode.Created : HttpStatusCode.NoContent);
                    if (sent.Count == 6) Assert.Equal(HttpStatusCode.Created, await system.SendAsync(world.Client, u)); // its answer got lost
                }
                File.Delete(u.Body);
            }
            system.Queued.Clear();
            // Parts that arrived without finishing the file leave no trace on the phone (IosUploads does the same).
            system.Files.RemoveAll(f => f is { Parts: true } && sent.Count < 6);
        }
        Assert.Equal([0, 1, 2, 3, 4, 5], sent); // each once
        Assert.True(opened >= 3);
    }

    /// <summary>Fetches what it is given when told to, into files, as iOS does.</summary>
    private sealed class FakeDownloads(string spool, long space) : ISystemDownloads
    {
        public Dictionary<string, (SystemDownload Download, string? File)> Tasks { get; } = [];
        public int Fetched { get; private set; }
        public bool Leaves { get; set; } = true;
        public bool IsBusy => Tasks.Values.Any(t => t.File is null);
        public bool IsPaused => false;
        public (int Files, long Bytes) Room() => space - Tasks.Values.Sum(t => t.Download.Length) is > 0 and var left ? (10, left) : (0, 0);
        public IReadOnlyCollection<FetchedPiece> PiecesOf(int folderId) =>
            [.. Tasks.Select(t => new FetchedPiece(t.Key, t.Value.Download.Path, t.Value.Download.Size, t.Value.Download.Modified, t.Value.Download.From, t.Value.Download.Length, t.Value.File))];

        public bool Enqueue(SystemDownload download)
        {
            Tasks[Guid.NewGuid().ToString("N")] = (download, null);
            return true;
        }

        public void Release(IReadOnlyCollection<string> ids)
        {
            foreach (var id in ids)
                if (Tasks.Remove(id, out var t) && t.File is { } file) File.Delete(file);
        }

        public static async Task<(HttpStatusCode Status, byte[] Body)> GetAsync(HttpClient http, SystemDownload d, string header = DownloadTicketsDto.Header)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, d.Url);
            request.Headers.Add(header, d.Ticket);
            using var response = await http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsByteArrayAsync());
        }

        public async Task FetchAsync(HttpClient http)
        {
            Directory.CreateDirectory(spool);
            foreach (var (id, (d, file)) in Tasks.Where(t => t.Value.File is null).ToList())
            {
                Assert.Null(file);
                var (status, body) = await GetAsync(http, d);
                Assert.Equal((HttpStatusCode.OK, d.Length), (status, body.LongLength));
                var path = Path.Combine(spool, id);
                await File.WriteAllBytesAsync(path, body);
                Tasks[id] = (d, path);
                Fetched++;
            }
        }
    }

    [SkippableTheory]
    [InlineData(FolderEncryption.None, false)]
    [InlineData(FolderEncryption.Transport, false)]
    [InlineData(FolderEncryption.None, true)]
    [InlineData(FolderEncryption.Transport, true)]
    public async Task ALargeDownload_IsFetchedByTheSystemInRanges_AndPutTogetherByLaterRuns(FolderEncryption encryption, bool openedHalfway)
    {
        Skip.If(ApiWorld.Connection is null, NoPostgres);
        const int piece = 1024 * 1024;
        using var work = new TempDir();
        var (folder, device, _, source) = await SetUpAsync(work, $"down-{encryption}-{openedHalfway}", encryption, SyncMode.TwoWay);
        using var __ = device;
        var video = RandomNumberGenerator.GetBytes(7 * piece + 12_345);
        var deviceFolder = (await device.GetFoldersAsync()).Single(f => f.FolderId == folder.Id);
        async Task<(IStorageBackend Live, RemoteStorageBackend Backend)> OpenAsync()
        {
            var backend = new RemoteStorageBackend(device, folder.Id);
            return ((await RepositoryAccess.OpenFolderAsync(device, new FileClientStore(Path.Combine(work.Path, "client")), deviceFolder, backend)).Live, backend);
        }
        var (storage, _) = await OpenAsync();
        await storage.WriteAllBytesAsync("video.mov", video);
        await storage.WriteAllBytesAsync("small.txt", "small"u8.ToArray());

        var system = new FakeDownloads(Path.Combine(work.Path, "spool"), 4 * piece + 100); // two ranges at a time at most
        async Task<SyncResult> RunAsync()
        {
            var (live, backend) = await OpenAsync();
            var downloads = new GatewayDownloads(device, folder.Id, backend, live, system, unmeteredOnly: false) { Above = piece, PieceSize = piece, Small = 100_000 };
            return await new FolderSyncer(live, new ASync.Engine.Local.FileSystemTree(source), Path.Combine(work.Path, "state"),
                new SyncOptions { Mode = SyncMode.TwoWay, DeviceName = "phone", Downloads = downloads }).RunAsync();
        }

        var first = await RunAsync();
        Assert.Empty(first.Errors);
        Assert.Equal((1, 1, 2), (first.Incoming, first.Downloaded, system.Tasks.Count)); // the small one came right away
        Assert.Contains("video.mov", first.Retry);
        Assert.False(File.Exists(Path.Combine(source, "video.mov")));
        // A download's ticket uploads nothing, and is no ticket under the other name.
        var any = system.Tasks.Values.First().Download;
        Assert.Equal(HttpStatusCode.Unauthorized, (await FakeDownloads.GetAsync(world.Client, any with { Ticket = any.Ticket[..^4] + "AAAA" })).Status);
        using (var put = new HttpRequestMessage(HttpMethod.Put, UploadTicketsDto.Path) { Content = new ByteArrayContent([1]) })
        {
            put.Headers.Add(UploadTicketsDto.Header, any.Ticket);
            using var refused = await world.Client.SendAsync(put);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        var runs = 0;
        SyncResult last = first;
        while (last.Incoming > 0 && ++runs < 12)
        {
            await system.FetchAsync(world.Client);
            Assert.True(system.Tasks.Values.Sum(t => t.Download.Length) <= 4 * piece + 100);
            system.Leaves = !(openedHalfway && runs == 2);
            last = await RunAsync();
            Assert.Empty(last.Errors);
        }
        Assert.Equal(video, await File.ReadAllBytesAsync(Path.Combine(source, "video.mov")));
        Assert.Empty(system.Tasks);
        Assert.Empty(Directory.GetFiles(Path.Combine(work.Path, "spool")));
        if (openedHalfway) Assert.Equal((2, 4), (runs, system.Fetched)); // the open app did the rest itself
        else Assert.InRange(system.Fetched, 7, 9); // each range once

        // Another version meanwhile: the old one's ticket is refused, and what was fetched of it is dropped.
        await storage.WriteAllBytesAsync("video.mov", RandomNumberGenerator.GetBytes(3 * piece));
        system.Leaves = true;
        Assert.Equal(1, (await RunAsync()).Incoming);
        await system.FetchAsync(world.Client);
        var old = system.Tasks.Values.First().Download;
        var newest = RandomNumberGenerator.GetBytes(3 * piece + 5);
        await storage.WriteAllBytesAsync("video.mov", newest);
        Assert.Equal(HttpStatusCode.Conflict, (await FakeDownloads.GetAsync(world.Client, old)).Status);
        system.Leaves = false;
        Assert.Equal((0, 1), ((last = await RunAsync()).Incoming, last.Downloaded));
        Assert.Equal(newest, await File.ReadAllBytesAsync(Path.Combine(source, "video.mov")));
        Assert.Empty(system.Tasks);
    }

    [SkippableFact]
    public async Task APartsUpload_NeverReplacesAFile_AndPutsItInPlaceOnce()
    {
        Skip.If(ApiWorld.Connection is null, NoPostgres);
        const int part = 5 * 1024 * 1024;
        using var work = new TempDir();
        var (folder, device, _, _) = await SetUpAsync(work, "part-rules", FolderEncryption.None);
        using var __ = device;
        var content = RandomNumberGenerator.GetBytes(part + 10);
        const long mtime = 1_700_000_000_000;
        var storage = new RemoteStorageBackend(device, folder.Id);
        string Hash(int number) => Convert.ToHexStringLower(SHA256.HashData(Part(number)));
        byte[] Part(int number) => number == 0 ? content[..part] : content[part..];
        async Task<(Guid Id, List<string> Tickets)> StartAsync(string path)
        {
            var upload = await device.StartTicketUploadAsync(folder.Id, new StartTicketUploadRequest(path, content.Length, mtime, part));
            Assert.Equal((part, 2), (upload.PartSize, upload.PartCount));
            return (upload.Id, (await device.GetPartTicketsAsync(folder.Id, upload.Id,
                new UploadPartTicketsRequest([new UploadPartTicket(0, part, Hash(0)), new UploadPartTicket(1, 10, Hash(1))]))).Tickets);
        }
        async Task<HttpStatusCode> PutAsync(string ticket, byte[] body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, UploadTicketsDto.Path) { Content = new ByteArrayContent(body) };
            request.Headers.Add(UploadTicketsDto.Header, ticket);
            using var response = await world.Client.SendAsync(request);
            return response.StatusCode;
        }

        // Another file came there while the parts were on their way: it stays, and the upload is over.
        var one = await StartAsync("one.mov");
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(one.Tickets[1], Part(0)));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(one.Tickets[0], Part(0)));
        Assert.Equal([0], (await device.StartTicketUploadAsync(folder.Id, new StartTicketUploadRequest("one.mov", content.Length, mtime, part))).ReceivedParts);
        await storage.WriteAsync("one.mov", new MemoryStream([1, 2, 3]));
        Assert.Equal(HttpStatusCode.Conflict, await PutAsync(one.Tickets[1], Part(1)));
        Assert.Equal([1, 2, 3], await storage.ReadAllBytesAsync("one.mov"));
        Assert.Equal(HttpStatusCode.NotFound, await PutAsync(one.Tickets[0], Part(0)));

        // The last two parts together: the file is there once.
        var two = await StartAsync("two.mov");
        var both = await Task.WhenAll(PutAsync(two.Tickets[0], Part(0)), PutAsync(two.Tickets[1], Part(1)));
        Assert.Contains(HttpStatusCode.Created, both);
        Assert.Equal(content, await storage.ReadAllBytesAsync("two.mov"));

        // Not before every part is there.
        var three = await StartAsync("three.mov");
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(three.Tickets[0], Part(0)));
        Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<ApiException>(() => device.CompleteTicketUploadAsync(folder.Id, three.Id))).Status);
        Assert.Equal(HttpStatusCode.Created, await PutAsync(three.Tickets[1], Part(1)));
        Assert.Equal(content, await storage.ReadAllBytesAsync("three.mov"));
    }

    [SkippableFact]
    public async Task ATicket_StoresOnlyItsOwnFile_NeverOverAnother_AndEndsWithTheDevicesAccess()
    {
        Skip.If(ApiWorld.Connection is null, NoPostgres);
        using var work = new TempDir();
        var (folder, device, identity, _) = await SetUpAsync(work, "tickets", FolderEncryption.None);
        using var __ = device;
        var content = RandomNumberGenerator.GetBytes(5_000);
        const long mtime = 1_700_000_000_000;

        async Task<string> TicketAsync(string path) => (await device.GetUploadTicketsAsync(folder.Id,
            new UploadTicketsRequest([new UploadTicketFile(path, content.Length, mtime, Convert.ToHexStringLower(SHA256.HashData(content)))]))).Tickets.Single();
        async Task<HttpStatusCode> PutAsync(string? ticket, byte[] body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, UploadTicketsDto.Path) { Content = new ByteArrayContent(body) };
            if (ticket is not null) request.Headers.Add(UploadTicketsDto.Header, ticket);
            using var response = await world.Client.SendAsync(request);
            return response.StatusCode;
        }
        async Task<HttpStatusCode> RefusedAsync(Func<Task> ask) => (await Assert.ThrowsAsync<ApiException>(ask)).Status;

        // Not the folder's own records, nor outside of it.
        Assert.Equal(HttpStatusCode.BadRequest, await RefusedAsync(() => TicketAsync(".async/layout.json")));
        Assert.Equal(HttpStatusCode.BadRequest, await RefusedAsync(() => TicketAsync("../other/file")));

        // While the folder is converted no; a conversion that is over does not matter.
        async Task ConversionAsync(bool running)
        {
            using var scope = world.Server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.Folders.SingleAsync(f => f.Id == folder.Id);
            row.ConversionJson = JsonSerializer.Serialize(new { kind = 0, encryption = 0, runBy = "device", running, step = "", done = 0, total = 0, started = DateTime.UtcNow }, JsonSerializerOptions.Web);
            await db.SaveChangesAsync();
        }
        await ConversionAsync(running: true);
        Assert.Equal(HttpStatusCode.Conflict, await RefusedAsync(() => TicketAsync("one.jpg")));
        await ConversionAsync(running: false);

        var ticket = await TicketAsync("one.jpg");
        Assert.Equal(HttpStatusCode.Unauthorized, await PutAsync(null, content));
        Assert.Equal(HttpStatusCode.Unauthorized, await PutAsync(ticket[..^4] + "AAAA", content));
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(ticket, content[..100]));
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(ticket, RandomNumberGenerator.GetBytes(content.Length)));
        var storage = new RemoteStorageBackend(device, folder.Id);
        Assert.Null(await storage.StatAsync("one.jpg"));

        // Another file came there first: it stays.
        await storage.WriteAsync("one.jpg", new MemoryStream([1, 2, 3]));
        Assert.Equal(HttpStatusCode.Conflict, await PutAsync(ticket, content));
        Assert.Equal([1, 2, 3], await storage.ReadAllBytesAsync("one.jpg"));

        var paused = await TicketAsync("two.jpg");
        await device.UpdateOwnSettingsAsync(folder.Id, new UpdateDeviceFolderRequest(Paused: true));
        Assert.Equal(HttpStatusCode.Conflict, await PutAsync(paused, content));
        await device.UpdateOwnSettingsAsync(folder.Id, new UpdateDeviceFolderRequest(Paused: false));
        using (var revoke = await world.SendAsync(HttpMethod.Delete, $"api/devices/{identity.DeviceId}", world.AliceToken)) Assert.True(revoke.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await PutAsync(paused, content));
    }
}
