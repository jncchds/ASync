using System.Net;
using System.Net.Http.Json;
using ASync.Contracts;

namespace ASync.Tests.Api;

/// <summary>
/// What one device ignores in a folder (task 27) through the real server and PostgreSQL: set by the web UI (attach), by the device
/// itself (its own settings, creating and joining folders), kept when not sent, shown to the device with the folder's own excludes,
/// limited like the folder's; and the presets per device system.
/// </summary>
[Trait("Category", "Api")]
public class ApiDeviceExcludesTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    private static async Task<T> Read<T>(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return (await r.Content.ReadFromJsonAsync<T>(ApiWorld.Json))!;
    }

    private async Task<DeviceFolderDto> DevicesViewAsync(string deviceToken, int folderId)
    {
        using var list = await world.SendAsync(HttpMethod.Get, "api/sync/folders", deviceToken);
        return (await Read<List<DeviceFolderDto>>(list)).Single(f => f.FolderId == folderId);
    }

    [SkippableFact]
    public async Task ADevicesExcludes_AreItsOwn_KeptWhenNotSent_AndAddedToTheFolders()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var folder = await world.PostAsync<FolderDto>("api/folders",
            new SaveFolderRequest("Home", SyncMode.Backup, FolderEncryption.Transport, FolderKind.Files, world.AliceBackend, "home-excl", Excludes: ["*.iso"]),
            world.AliceToken);
        var (pc, pcToken) = await world.EnrollAsync(world.AliceToken, "alice-pc", platform: DevicePlatform.Windows);

        // The web UI attaches it with a preset's patterns (trimmed, without duplicates).
        FolderDto attached;
        using (var attach = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken,
                   new AttachDeviceRequest(pc, @"C:\Users\alice", Excludes: [" /AppData/Local ", "/AppData/Local", "", "Thumbs.db"])))
            attached = await Read<FolderDto>(attach);
        Assert.Equal(["/AppData/Local", "Thumbs.db"], attached.Devices.Single(d => d.DeviceId == pc).Excludes!);

        // The device sees the folder's and its own, apart and combined.
        var seen = await DevicesViewAsync(pcToken, folder.Id);
        Assert.Equal(["*.iso"], seen.Excludes!);
        Assert.Equal(["/AppData/Local", "Thumbs.db"], seen.DeviceExcludes!);
        Assert.Equal(["*.iso", "/AppData/Local", "Thumbs.db"], seen.AllExcludes);

        // Pausing from the web UI without excludes keeps them.
        using (var pause = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken,
                   new AttachDeviceRequest(pc, @"C:\Users\alice", Paused: true)))
            Assert.Equal(["/AppData/Local", "Thumbs.db"], (await Read<FolderDto>(pause)).Devices.Single().Excludes!);

        // The device changes its own (the app's ignore tree); other settings keep them.
        using (var own = await world.SendAsync(HttpMethod.Patch, $"api/sync/folders/{folder.Id}", pcToken,
                   new UpdateDeviceFolderRequest(Excludes: ["/Videos"])))
            Assert.Equal(["/Videos"], (await Read<DeviceFolderDto>(own)).DeviceExcludes!);
        using (var resume = await world.SendAsync(HttpMethod.Patch, $"api/sync/folders/{folder.Id}", pcToken, new UpdateDeviceFolderRequest(Paused: false)))
            Assert.Equal(["/Videos"], (await Read<DeviceFolderDto>(resume)).DeviceExcludes!);
        // Cleared with an empty list.
        using (var clear = await world.SendAsync(HttpMethod.Patch, $"api/sync/folders/{folder.Id}", pcToken, new UpdateDeviceFolderRequest(Excludes: [])))
            Assert.Empty((await Read<DeviceFolderDto>(clear)).DeviceExcludes!);

        // Too many: refused, nothing changed.
        using (var many = await world.SendAsync(HttpMethod.Patch, $"api/sync/folders/{folder.Id}", pcToken,
                   new UpdateDeviceFolderRequest(Excludes: [.. Enumerable.Range(0, ExcludeRules.MaxPatterns + 1).Select(i => $"/f{i}")])))
            Assert.Equal(HttpStatusCode.BadRequest, many.StatusCode);
        Assert.Empty((await DevicesViewAsync(pcToken, folder.Id)).DeviceExcludes!);
    }

    [SkippableFact]
    public async Task ADevice_CreatesAndJoinsFolders_WithItsExcludes()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var (phone, phoneToken) = await world.EnrollAsync(world.AliceToken, "alice-phone-ex", platform: DevicePlatform.Android);
        var created = await Read<DeviceFolderCreatedDto>(await world.SendAsync(HttpMethod.Post, "api/sync/folders", phoneToken,
            new DeviceCreateFolderRequest(new SaveFolderRequest("Phone", SyncMode.Backup, FolderEncryption.Transport, FolderKind.Files, world.AliceBackend, "phone-ex"),
                "/storage/emulated/0", Excludes: ["/Android", ".thumbnails"])));
        Assert.Equal(["/Android", ".thumbnails"], created.Folder.DeviceExcludes!);
        var shown = await Read<FolderDto>(await world.SendAsync(HttpMethod.Get, $"api/folders/{created.Folder.FolderId}", world.AliceToken));
        Assert.Equal(["/Android", ".thumbnails"], shown.Devices.Single(d => d.DeviceId == phone).Excludes!);

        var joined = await Read<DeviceFolderDto>(await world.SendAsync(HttpMethod.Post, $"api/sync/folders/{world.AliceFolder}/join", phoneToken,
            new DeviceJoinFolderRequest("/storage/emulated/0/Documents", Excludes: ["*.tmp"])));
        Assert.Equal(["*.tmp"], joined.DeviceExcludes!);
    }

    [SkippableFact]
    public async Task Presets_ForADevicesSystem_AllWhenNotKnown()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var windows = await Read<List<FolderPresetDto>>(await world.SendAsync(HttpMethod.Get, "api/devices/presets?platform=Windows", world.AliceToken));
        Assert.NotEmpty(windows);
        Assert.All(windows, p => Assert.Contains(DevicePlatform.Windows, p.Platforms));
        var cli = await Read<List<FolderPresetDto>>(await world.SendAsync(HttpMethod.Get, "api/devices/presets?platform=Cli", world.AliceToken));
        Assert.Equal(FolderPresets.All.Count, cli.Count);
        var all = await Read<List<FolderPresetDto>>(await world.SendAsync(HttpMethod.Get, "api/devices/presets", world.AliceToken));
        Assert.Equal(FolderPresets.All.Count, all.Count);
        // People's endpoint: not for devices.
        using var device = await world.SendAsync(HttpMethod.Get, "api/devices/presets", world.AliceDeviceToken);
        Assert.Equal(HttpStatusCode.Forbidden, device.StatusCode);
    }
}
