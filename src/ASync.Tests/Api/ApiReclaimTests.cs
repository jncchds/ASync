using System.Net;
using System.Net.Http.Json;
using ASync.Client.Core;
using ASync.Contracts;

namespace ASync.Tests.Api;

/// <summary>
/// Reclaiming a device after a reinstall, through the real server and PostgreSQL with the real client: a laptop syncs a
/// folder and is removed; the app, installed again, enrolls as a new device that joins another folder; its owner reclaims the
/// laptop with it. The client then signs in as the laptop (its id and name, kept by the host), sees both folders, and the new
/// entry is gone from the device list; the laptop's old key no longer signs in. What may not be reclaimed is refused.
/// </summary>
[Trait("Category", "Api")]
public class ApiReclaimTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    private async Task<AsyncApiClient> EnrollClientAsync(string name, DevicePlatform platform)
    {
        var code = await world.PostAsync<EnrollmentCreatedDto>("api/devices/enrollments", new CreateEnrollmentRequest(), world.AliceToken);
        var client = new AsyncApiClient(world.Server.Server.BaseAddress.ToString(), handler: world.Server.Server.CreateHandler())
        {
            IdentityReplaced = id => Replaced.Add(id),
        };
        await client.EnrollAsync(code.Code, name, platform);
        return client;
    }

    private List<DeviceIdentity> Replaced { get; } = [];

    private async Task<List<DeviceDto>> DevicesAsync()
    {
        using var r = await world.SendAsync(HttpMethod.Get, "api/devices", world.AliceToken);
        return (await r.Content.ReadFromJsonAsync<List<DeviceDto>>(ApiWorld.Json))!;
    }

    private async Task<FolderDto> FolderAsync(string name, string root) => await world.PostAsync<FolderDto>("api/folders",
        new SaveFolderRequest(name, SyncMode.Backup, FolderEncryption.Transport, FolderKind.Files, world.AliceBackend, root), world.AliceToken);

    [SkippableFact]
    public async Task AReinstall_ReclaimsARemovedLaptop_AndSignsInAsIt()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        using var before = await EnrollClientAsync("CHDS-BOOK", DevicePlatform.Windows);
        var laptop = before.Identity!.DeviceId;
        await before.GetTokenAsync();
        var docs = await FolderAsync("Laptop docs", "reclaim-docs");
        using (var attach = await world.SendAsync(HttpMethod.Put, $"api/folders/{docs.Id}/devices", world.AliceToken,
                   new AttachDeviceRequest(laptop, @"C:\Users\check", Excludes: ["/AppData"])))
            Assert.True(attach.IsSuccessStatusCode);
        using (var revoke = await world.SendAsync(HttpMethod.Delete, $"api/devices/{laptop}", world.AliceToken))
            Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);

        // Installed again: a new device, which already joined another folder from its app.
        using var after = await EnrollClientAsync("CHDS-BOOK", DevicePlatform.Windows);
        var reinstall = after.Identity!.DeviceId;
        var photos = await FolderAsync("Laptop pictures", "reclaim-pics");
        using (var attach = await world.SendAsync(HttpMethod.Put, $"api/folders/{photos.Id}/devices", world.AliceToken,
                   new AttachDeviceRequest(reinstall, @"C:\Users\check\Pictures")))
            Assert.True(attach.IsSuccessStatusCode);
        Assert.Single(await after.GetFoldersAsync());

        // Another system, itself, and someone else's device are refused.
        using var phone = await EnrollClientAsync("phone", DevicePlatform.Android);
        using (var other = await world.SendAsync(HttpMethod.Post, $"api/devices/{reinstall}/reclaim", world.AliceToken,
                   new ReclaimDeviceRequest(phone.Identity!.DeviceId)))
            Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        using (var self = await world.SendAsync(HttpMethod.Post, $"api/devices/{reinstall}/reclaim", world.AliceToken, new ReclaimDeviceRequest(reinstall)))
            Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);
        using (var bob = await world.SendAsync(HttpMethod.Post, $"api/devices/{reinstall}/reclaim", world.BobToken, new ReclaimDeviceRequest(laptop)))
            Assert.Equal(HttpStatusCode.NotFound, bob.StatusCode);

        using (var reclaim = await world.SendAsync(HttpMethod.Post, $"api/devices/{reinstall}/reclaim", world.AliceToken, new ReclaimDeviceRequest(laptop)))
        {
            Assert.True(reclaim.IsSuccessStatusCode, await reclaim.Content.ReadAsStringAsync());
            var dto = (await reclaim.Content.ReadFromJsonAsync<DeviceDto>(ApiWorld.Json))!;
            Assert.Equal(laptop, dto.Id);
            Assert.Null(dto.RevokedAt);
        }
        var list = await DevicesAsync();
        Assert.Null(list.Single(d => d.Id == laptop).RevokedAt);
        Assert.Equal(laptop, list.Single(d => d.Id == reinstall).ReplacedById);

        // The app signs in with the id it knows and becomes the laptop; the host is told, to keep it.
        await after.GetTokenAsync(forceRefresh: true);
        Assert.Equal(laptop, after.Identity!.DeviceId);
        Assert.Equal("CHDS-BOOK", after.Identity.DeviceName);
        Assert.Equal(laptop, Assert.Single(Replaced).DeviceId);
        var folders = await after.GetFoldersAsync();
        Assert.Equal([docs.Id, photos.Id], folders.Select(f => f.FolderId).Order());
        Assert.Equal(["/AppData"], folders.Single(f => f.FolderId == docs.Id).DeviceExcludes!);

        // A stored identity with the reinstall's id still works (another process of the same app): it becomes the laptop too.
        using var stored = new AsyncApiClient(world.Server.Server.BaseAddress.ToString(), after.Identity with { DeviceId = reinstall },
            world.Server.Server.CreateHandler());
        await stored.GetTokenAsync();
        Assert.Equal(laptop, stored.Identity!.DeviceId);

        // The laptop's old key cannot sign in any more.
        await Assert.ThrowsAsync<DeviceRevokedException>(() => before.GetTokenAsync(forceRefresh: true));

        // A reinstall that was folded in cannot be reclaimed again.
        using var third = await EnrollClientAsync("CHDS-BOOK", DevicePlatform.Windows);
        using (var again = await world.SendAsync(HttpMethod.Post, $"api/devices/{third.Identity!.DeviceId}/reclaim", world.AliceToken,
                   new ReclaimDeviceRequest(reinstall)))
            Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }
}
