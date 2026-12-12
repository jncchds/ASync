using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using ASync.Client.Core;
using ASync.Client.Core.Sync;
using ASync.Contracts;
using ASync.Tests.Engine;

namespace ASync.Tests.Api;

/// <summary>
/// Browsing a Backup folder's snapshots the way the web UI does, through the real server and PostgreSQL: the real client backs up
/// a small tree through the storage gateway, then the owner lists the snapshots, reads directories and downloads through
/// short-lived links. Tree listing, ZIPs and tickets have unit tests (SnapshotServiceTests); refusals for other people and
/// devices are covered by ApiSecurityTests.
/// </summary>
[Trait("Category", "Api")]
public class ApiSnapshotTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    [SkippableFact]
    public async Task ADevicesBackup_IsListed_Browsed_AndDownloadedThroughLinks()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        using var work = new TempDir();
        var source = Directory.CreateDirectory(Path.Combine(work.Path, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "readme.txt"), "Hello from the snapshot test.");
        Directory.CreateDirectory(Path.Combine(source, "docs/deep"));
        File.WriteAllText(Path.Combine(source, "docs/notes – ünïcode.md"), "notes");
        var big = new byte[300_000];
        new Random(42).NextBytes(big);
        File.WriteAllBytes(Path.Combine(source, "docs/deep/big.bin"), big);

        var folder = await world.PostAsync<FolderDto>("api/folders",
            new SaveFolderRequest("Backup", SyncMode.Backup, FolderEncryption.Transport, FolderKind.Files, world.AliceBackend, "snapshots"), world.AliceToken);
        var code = await world.PostAsync<EnrollmentCreatedDto>("api/devices/enrollments", new CreateEnrollmentRequest(), world.AliceToken);
        using var device = new AsyncApiClient(world.Server.Server.BaseAddress.ToString(), handler: world.Server.Server.CreateHandler());
        var identity = await device.EnrollAsync(code.Code, "backup-laptop", DevicePlatform.Linux);
        using (var attach = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken, new AttachDeviceRequest(identity.DeviceId, source)))
            Assert.True(attach.IsSuccessStatusCode, await attach.Content.ReadAsStringAsync());

        var deviceFolder = (await device.GetFoldersAsync()).Single(f => f.FolderId == folder.Id);
        var repo = await RepositoryAccess.OpenAsync(device, new FileClientStore(Path.Combine(work.Path, "client")), deviceFolder,
            new RemoteStorageBackend(device, folder.Id));
        var (made, _) = await new BackupJob(repo, deviceFolder, identity.DeviceId).RunAsync();
        await device.ReportAsync(folder.Id, new SyncReportRequest(true, null, Uploaded: made.Stats.FilesNew));

        // The list names the device; the folder shows its last run.
        var list = await GetAsync<List<SnapshotDto>>($"api/folders/{folder.Id}/snapshots");
        var snapshot = Assert.Single(list);
        Assert.Equal((made.Id, "backup-laptop", 3), (snapshot.Id, snapshot.DeviceName, snapshot.FilesNew));
        Assert.True((await GetAsync<FolderDto>($"api/folders/{folder.Id}")).Devices.Single().LastSyncOk);

        var root = await GetAsync<SnapshotTreeDto>($"api/folders/{folder.Id}/snapshots/{made.Id}/tree");
        Assert.Equal(["docs", "readme.txt"], root.Nodes.Select(n => n.Name));

        // Downloads: a link per file or directory, used without a token.
        async Task<HttpResponseMessage> DownloadAsync(string path, bool zip = false)
        {
            var link = await world.PostAsync<SnapshotDownloadLinkDto>($"api/folders/{folder.Id}/snapshots/{made.Id}/download-link", new { path, zip }, world.AliceToken);
            return await world.SendAsync(HttpMethod.Get, link.Url, null);
        }

        using (var file = await DownloadAsync("docs/deep/big.bin"))
        {
            Assert.Equal(big, await file.Content.ReadAsByteArrayAsync());
            Assert.Equal(("attachment", "big.bin"), (file.Content.Headers.ContentDisposition!.DispositionType, file.Content.Headers.ContentDisposition.FileNameStar));
        }
        using (var unicode = await DownloadAsync("docs/notes – ünïcode.md"))
            Assert.Equal("notes – ünïcode.md", unicode.Content.Headers.ContentDisposition!.FileNameStar);
        using (var zip = await DownloadAsync("docs", zip: true))
        {
            using var archive = new ZipArchive(await zip.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
            Assert.Equal(["deep/big.bin", "notes – ünïcode.md"], archive.Entries.Select(e => e.FullName).Order());
        }
        using (var fileAsZip = await DownloadAsync("readme.txt", zip: true))
            Assert.Equal(HttpStatusCode.BadRequest, fileAsZip.StatusCode);

        var url = (await world.PostAsync<SnapshotDownloadLinkDto>($"api/folders/{folder.Id}/snapshots/{made.Id}/download-link",
            new { path = "readme.txt" }, world.AliceToken)).Url;
        using (var tampered = await world.SendAsync(HttpMethod.Get, url[..^6] + "AAAAAA", null))
            Assert.Equal(HttpStatusCode.Forbidden, tampered.StatusCode);
    }

    private async Task<T> GetAsync<T>(string url)
    {
        using var response = await world.SendAsync(HttpMethod.Get, url, world.AliceToken);
        Assert.True(response.IsSuccessStatusCode, $"GET {url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(ApiWorld.Json))!;
    }
}
