using System.Net;
using System.Text.Json.Serialization;
using ASync.Api.Hubs;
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
        var kept = new TaskCompletionSource<SyncEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<SyncEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<SyncEvent>("event", e =>
        {
            if (e.Name == SyncEvents.SyncNow && !received.TrySetResult(e)) kept.TrySetResult(e);
            if (e.Name == SyncEvents.CancelRun) cancelled.TrySetResult(e);
        });
        var liveness = world.Server.Services.GetRequiredService<IDeviceLiveness>();
        Assert.False(await liveness.AnswersAsync(pc));
        await hub.StartAsync();
        var connections = world.Server.Services.GetRequiredService<DeviceConnections>();
        for (var i = 0; i < 200 && !connections.IsConnected(pc); i++) await Task.Delay(50); // the server notes it right after the handshake
        Assert.True(await liveness.AnswersAsync(pc)); // an app without "ping" (before 1.10): the connection itself answers
        using (hub.On("ping", async () => { await Task.Delay(Timeout.Infinite); return true; }))
            Assert.False(await liveness.AnswersAsync(pc)); // suspended: connected, but nobody answers

        using (var ok = await world.SendAsync(HttpMethod.Post, url, world.AliceToken))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Contains("syncing", await ok.Content.ReadAsStringAsync());
        }
        var e = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(folder.Id.ToString(), e.Args[0]?.ToString());
        Assert.Equal(RunConditionsDto.All, global::ASync.Client.Core.SyncAgent.IgnoredConditions(e.Args[1])); // no body: every condition ignored

        // The run conditions it ignores go along; with some kept, the answer says it may wait.
        using (var conditions = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken,
                   new AttachDeviceRequest(pc, @"C:\Users\alice\Documents", Conditions: new RunConditionsDto(UnmeteredOnly: true, ChargingOnly: true))))
            Assert.True(conditions.IsSuccessStatusCode);
        using (var keeping = await world.SendAsync(HttpMethod.Post, url, world.AliceToken, new SyncNowRequest(new RunConditionsDto(ChargingOnly: true))))
        {
            Assert.Equal(HttpStatusCode.OK, keeping.StatusCode);
            Assert.Contains("as soon as", await keeping.Content.ReadAsStringAsync());
        }
        var withKept = await kept.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new RunConditionsDto(ChargingOnly: true), global::ASync.Client.Core.SyncAgent.IgnoredConditions(withKept.Args[1]));

        // What the device reports doing shows on the folder; Stop reaches it; going offline forgets the state.
        var started = DateTimeOffset.UtcNow;
        await hub.InvokeAsync("ReportFolderState", folder.Id, new FolderLiveStateDto(RunningSince: started));
        var live = (await world.GetAsync<FolderDto>($"api/folders/{folder.Id}", world.AliceToken)).Devices.Single();
        Assert.Equal(started.ToUnixTimeSeconds(), live.RunningSince?.ToUnixTimeSeconds());
        using (var stop = await world.SendAsync(HttpMethod.Post, $"api/folders/{folder.Id}/devices/{pc}/cancel", world.AliceToken))
            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        Assert.Equal(folder.Id.ToString(), (await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10))).Args.Single()?.ToString());
        await hub.InvokeAsync("ReportFolderState", folder.Id, new FolderLiveStateDto(Waiting: "Waiting for Wi-Fi"));
        live = (await world.GetAsync<FolderDto>($"api/folders/{folder.Id}", world.AliceToken)).Devices.Single();
        Assert.Null(live.RunningSince);
        Assert.Equal("Waiting for Wi-Fi", live.Waiting);
        using (var bobStop = await world.SendAsync(HttpMethod.Post, $"api/folders/{folder.Id}/devices/{pc}/cancel", world.BobToken))
            Assert.Equal(HttpStatusCode.NotFound, bobStop.StatusCode);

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
