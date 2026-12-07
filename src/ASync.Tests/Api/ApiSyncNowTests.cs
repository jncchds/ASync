using System.Net;
using System.Text.Json.Serialization;
using ASync.Contracts;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace ASync.Tests.Api;

/// <summary>
/// Sync now for one device of a folder from the web UI (<c>POST /api/folders/{id}/devices/{deviceId}/sync</c>), and a removed
/// device's membership: an offline device is refused (no push here), a connected one gets <see cref="SyncEvents.SyncNow"/>
/// with the folder's id, a paused one is refused, others' folders are not found; a removed device cannot sync or change its
/// settings, and the message says what to do.
/// </summary>
[Trait("Category", "Api")]
public class ApiSyncNowTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    [SkippableFact]
    public async Task SyncNow_ReachesAConnectedDevice_AndExplainsTheRest()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var folder = await world.PostAsync<FolderDto>("api/folders",
            new SaveFolderRequest("Docs", SyncMode.Backup, FolderEncryption.Transport, FolderKind.Files, world.AliceBackend, "sync-now"),
            world.AliceToken);
        var (pc, pcToken) = await world.EnrollAsync(world.AliceToken, "alice-sync-now", platform: DevicePlatform.Windows);
        using (var attach = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken,
                   new AttachDeviceRequest(pc, @"C:\Users\alice\Documents")))
            Assert.True(attach.IsSuccessStatusCode, await attach.Content.ReadAsStringAsync());
        var url = $"api/folders/{folder.Id}/devices/{pc}/sync";

        using (var offline = await world.SendAsync(HttpMethod.Post, url, world.AliceToken))
        {
            Assert.Equal(HttpStatusCode.Conflict, offline.StatusCode);
            Assert.Contains("offline", await offline.Content.ReadAsStringAsync());
        }

        var received = new TaskCompletionSource<SyncEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(world.Server.Server.BaseAddress, "hubs/sync"), o =>
            {
                o.Transports = HttpTransportType.LongPolling;
                o.HttpMessageHandlerFactory = _ => world.Server.Server.CreateHandler();
                o.AccessTokenProvider = () => Task.FromResult<string?>(pcToken);
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();
        hub.On<SyncEvent>("event", e => { if (e.Name == SyncEvents.SyncNow) received.TrySetResult(e); });
        await hub.StartAsync();

        using (var ok = await world.SendAsync(HttpMethod.Post, url, world.AliceToken))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Contains("syncing", await ok.Content.ReadAsStringAsync());
        }
        var e = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(folder.Id.ToString(), e.Args.Single()?.ToString());

        // Someone else's folder, and a device token, get nowhere.
        using (var bob = await world.SendAsync(HttpMethod.Post, url, world.BobToken)) Assert.Equal(HttpStatusCode.NotFound, bob.StatusCode);
        using (var device = await world.SendAsync(HttpMethod.Post, url, pcToken)) Assert.Equal(HttpStatusCode.Forbidden, device.StatusCode);

        // Paused there: resume first.
        using (var pause = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken,
                   new AttachDeviceRequest(pc, @"C:\Users\alice\Documents", Paused: true)))
            Assert.True(pause.IsSuccessStatusCode);
        using (var paused = await world.SendAsync(HttpMethod.Post, url, world.AliceToken))
        {
            Assert.Equal(HttpStatusCode.Conflict, paused.StatusCode);
            Assert.Contains("paused", await paused.Content.ReadAsStringAsync());
        }
    }

    [SkippableFact]
    public async Task ARemovedDevicesMembership_CannotSyncOrChange_AndSaysSo()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var folder = await world.PostAsync<FolderDto>("api/folders",
            new SaveFolderRequest("Laptop", SyncMode.Backup, FolderEncryption.Transport, FolderKind.Files, world.AliceBackend, "removed-dev"),
            world.AliceToken);
        var (old, _) = await world.EnrollAsync(world.AliceToken, "alice-old-laptop", platform: DevicePlatform.Windows);
        using (var attach = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken,
                   new AttachDeviceRequest(old, @"C:\Users\alice")))
            Assert.True(attach.IsSuccessStatusCode);
        using (var revoke = await world.SendAsync(HttpMethod.Delete, $"api/devices/{old}", world.AliceToken))
            Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);

        using (var sync = await world.SendAsync(HttpMethod.Post, $"api/folders/{folder.Id}/devices/{old}/sync", world.AliceToken))
        {
            Assert.Equal(HttpStatusCode.Conflict, sync.StatusCode);
            Assert.Contains("removed", await sync.Content.ReadAsStringAsync());
        }
        using (var edit = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken,
                   new AttachDeviceRequest(old, @"C:\Users\alice", Paused: true)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, edit.StatusCode);
            Assert.Contains("Move to", await edit.Content.ReadAsStringAsync());
        }
        // Removing it from the folder still works.
        using (var detach = await world.SendAsync(HttpMethod.Delete, $"api/folders/{folder.Id}/devices/{old}", world.AliceToken))
            Assert.True(detach.IsSuccessStatusCode);
    }
}
