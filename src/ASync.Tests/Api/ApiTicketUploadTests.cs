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
        public (int Files, long Bytes) Room() => (10 - Queued.Count, 1_000_000);
        public IReadOnlyCollection<HandedUpload> Of(int folderId) => Files;
        public void Recorded(int folderId, IReadOnlyCollection<string> paths) => Files.RemoveAll(f => paths.Contains(f.Path));
        public void Cancel(int? folderId) { }

        public bool Enqueue(SystemUpload upload)
        {
            Queued.Add(upload);
            Files.Add(new HandedUpload(upload.Path, upload.Size, upload.Modified, false));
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

    private async Task<(FolderDto Folder, AsyncApiClient Device, DeviceIdentity Identity, string Source)> SetUpAsync(TempDir work, string name, FolderEncryption encryption)
    {
        var source = Directory.CreateDirectory(Path.Combine(work.Path, "source")).FullName;
        var folder = await world.PostAsync<FolderDto>("api/folders",
            new SaveFolderRequest(name, SyncMode.Backup, encryption, FolderKind.Files, world.AliceBackend, name), world.AliceToken);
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
                { HandOff = new GatewayHandOff(device, folder.Id, open, system, unmeteredOnly: true) }.RunAsync();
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

        // Not the folder's own records, nor outside of it; not for folders that sync both ways.
        Assert.Equal(HttpStatusCode.BadRequest, await RefusedAsync(() => TicketAsync(".async/layout.json")));
        Assert.Equal(HttpStatusCode.BadRequest, await RefusedAsync(() => TicketAsync("../other/file")));
        using (var twoWay = await world.SendAsync(HttpMethod.Post, $"api/sync/folders/{world.AliceFolder}/storage/upload-tickets", world.AliceDeviceToken,
                   new UploadTicketsRequest([new UploadTicketFile("x", 1, mtime, new string('a', 64))])))
            Assert.Equal(HttpStatusCode.Conflict, twoWay.StatusCode);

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
