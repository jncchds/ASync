using System.Net.Http.Json;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Engine.Open;
using Microsoft.Extensions.DependencyInjection;

namespace ASync.Tests.Api;

/// <summary><c>GET /api/log</c>: the server's log for admins, and <c>GET /api/log/mine</c>: each person's own (who may call it: <see cref="ApiSecurityTests"/>).</summary>
[Trait("Category", "Api")]
public class ApiLogTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    private async Task<ServerLogPageDto> GetAsync(string query = "", string? token = null)
    {
        using var response = await world.SendAsync(HttpMethod.Get, $"api/log{query}", token ?? world.AliceToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ServerLogPageDto>(ApiWorld.Json))!;
    }

    private async Task ReportAsync(bool ok, string message)
    {
        using var response = await world.SendAsync(HttpMethod.Post, $"api/sync/folders/{world.AliceFolder}/report", world.AliceDeviceToken,
            new SyncReportRequest(ok, message));
        response.EnsureSuccessStatusCode();
    }

    [SkippableFact]
    public async Task ASyncReport_IsALine_WithNamesInsteadOfIds_AndFilters()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        await ReportAsync(true, "2 up, 1 down");
        await ReportAsync(false, "disk full");

        var folder = $"folder:{world.AliceFolder}";
        var page = await GetAsync($"?source={folder}");
        Assert.Equal(["Device \"alice-laptop\" could not sync folder \"Docs\": disk full", "Device \"alice-laptop\" finished syncing folder \"Docs\": 2 up, 1 down"],
            page.Lines.Take(2).Select(l => l.Message));
        Assert.All(page.Lines, l => Assert.Equal((LogSourceKind.Folder, "Docs"), (l.SourceKind, l.Source)));
        Assert.Contains(new ServerLogSourceDto(folder, LogSourceKind.Folder, "alice/Docs"), page.Sources);

        Assert.Equal("disk full", Assert.Single((await GetAsync($"?source={folder}&minLevel=Warning")).Lines).Message[^9..]);
        // The text is looked for in what the page shows, names included.
        Assert.Contains((await GetAsync("?text=LAPTOP%22%20finished")).Lines, l => l.Message.EndsWith("2 up, 1 down", StringComparison.Ordinal));
    }

    [SkippableFact]
    public async Task Pages_Back_AndFollowForward()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var log = world.Server.Services.GetRequiredService<ServerLog>();
        for (var i = 1; i <= 5; i++) log.Write(LogSeverity.Information, "Paging", $"line {i}");

        string[] Messages(ServerLogPageDto p) => [.. p.Lines.Select(l => l.Message)];
        var newest = await GetAsync("?source=server:Paging&limit=2");
        Assert.Equal(["line 5", "line 4"], Messages(newest));
        Assert.Equal(["line 3", "line 2"], Messages(await GetAsync($"?source=server:Paging&limit=2&before={newest.Lines[^1].Id}")));
        Assert.Equal(["line 5"], Messages(await GetAsync($"?source=server:Paging&after={newest.Lines[^1].Id}")));
        Assert.Empty((await GetAsync($"?source=server:Paging&after={newest.Lines[0].Id}")).Lines);
    }

    [SkippableFact]
    public async Task Admins_FilterByPerson_AndByWhoseDevice()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        await ReportAsync(true, "for the filters");
        var log = world.Server.Services.GetRequiredService<ServerLog>();
        log.Write(LogSeverity.Information, "Sync", $"Device {world.BobDevice} connected.", deviceId: world.BobDevice);

        var all = await GetAsync();
        Assert.Contains(new ServerLogSourceDto($"user:{world.BobId}", LogSourceKind.User, "bob"), all.Sources);
        Assert.Contains(new ServerLogSourceDto($"device:{world.BobDevice}", LogSourceKind.Device, "bob/bob-laptop"), all.Sources);

        var bobs = await GetAsync($"?source=user:{world.BobId}");
        Assert.NotEmpty(bobs.Lines);
        Assert.All(bobs.Lines, l => Assert.Equal("bob", l.User));
        // A device's lines include its syncs, which are about a folder too.
        Assert.Contains((await GetAsync($"?source=device:{world.AliceDevice}")).Lines, l => l.SourceKind == LogSourceKind.Folder && l.Message.EndsWith("for the filters", StringComparison.Ordinal));
        // Typed instead of chosen.
        var typed = await GetAsync("?text=bob/bob-lap");
        Assert.NotEmpty(typed.Lines);
        Assert.All(typed.Lines, l => Assert.Equal(("bob", "bob-laptop"), (l.User, l.Source)));
    }

    [SkippableFact]
    public async Task Mine_HasOnlyTheCallersLines_WithoutTheServersInnerWorkings()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        await ReportAsync(true, "alice's sync");
        var log = world.Server.Services.GetRequiredService<ServerLog>();
        log.Write(LogSeverity.Information, "Sync", $"Device {world.BobDevice} connected.", deviceId: world.BobDevice);
        log.Write(LogSeverity.Information, "Upload", "Upload x: .async/incoming/abc", deviceId: world.BobDevice, isInternal: true);
        log.Write(LogSeverity.Warning, "Sync", $"Device {world.BobDevice} could not send .async/incoming/0a1b: timeout", "a stack trace", deviceId: world.BobDevice);
        log.Write(LogSeverity.Information, "Sync", $"Device {world.BobDevice} in folder {world.AliceFolder}", folderId: world.AliceFolder, deviceId: world.BobDevice);
        log.Write(LogSeverity.Information, "Usage", "about nobody");

        var mine = await GetAsync("/mine", world.BobToken);
        Assert.Equal(["Device \"bob-laptop\" could not send (an upload in progress): timeout", "Device \"bob-laptop\" connected."], mine.Lines.Take(2).Select(l => l.Message));
        Assert.All(mine.Lines, l => Assert.Equal((null, null), (l.Detail, l.User)));
        Assert.DoesNotContain(mine.Lines, l => l.Message.Contains("alice", StringComparison.OrdinalIgnoreCase) || l.Message.Contains("nobody", StringComparison.Ordinal));
        Assert.DoesNotContain(mine.Sources, s => s.Kind == LogSourceKind.User || s.Label.Contains("alice", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(new ServerLogSourceDto($"device:{world.BobDevice}", LogSourceKind.Device, "bob-laptop"), mine.Sources);
        // Asking for somebody else's folder or account by its key finds nothing.
        Assert.Empty((await GetAsync($"/mine?source=folder:{world.AliceFolder}", world.BobToken)).Lines);
        Assert.Empty((await GetAsync($"/mine?source=user:{world.AliceId}", world.BobToken)).Lines);
        // Text that is only in what they do not see is not found either.
        Assert.Empty((await GetAsync("/mine?text=stack%20trace", world.BobToken)).Lines);
        // An admin's own log is their own too.
        Assert.All((await GetAsync("/mine")).Lines, l => Assert.DoesNotContain("bob", l.Message, StringComparison.OrdinalIgnoreCase));
    }

    [SkippableFact]
    public async Task ALargeFile_InAFolderTheServerDecrypts_HasItsRealName()
    {
        Skip.If(ApiWorld.Connection is null, "Set ASYNC_TEST_POSTGRES.");
        var folder = await world.PostAsync<FolderDto>("api/folders",
            new SaveFolderRequest("Secret", SyncMode.TwoWay, FolderEncryption.Transport, FolderKind.Files, world.AliceBackend, "secret"), world.AliceToken);
        using (var attach = await world.SendAsync(HttpMethod.Put, $"api/folders/{folder.Id}/devices", world.AliceToken, new AttachDeviceRequest(world.AliceDevice, "/home/alice/secret")))
            attach.EnsureSuccessStatusCode();

        await using var scope = world.Server.Services.CreateAsyncScope();
        var row = (await scope.ServiceProvider.GetRequiredService<IFolderRepository>().GetAsync(folder.Id))!;
        var backend = await scope.ServiceProvider.GetRequiredService<FolderBackendCache>().GetAsync(row);
        var tree = (EncryptedTreeBackend)(await scope.ServiceProvider.GetRequiredService<BackupRepositoryService>().OpenFolderAsync(row, backend, default)).Live;
        var (incoming, target) = (await tree.ToStoredAsync(".async/incoming/key1"), await tree.ToStoredAsync("trips/film.mkv"));

        var url = $"api/sync/folders/{folder.Id}/storage";
        var content = new byte[2_000_000];
        var upload = await world.PostAsync<UploadSessionDto>($"{url}/uploads", new StartUploadRequest(incoming, content.Length, null), world.AliceDeviceToken);
        using (var part = new HttpRequestMessage(HttpMethod.Put, $"{url}/uploads/{upload.Id}/parts/0") { Content = new ByteArrayContent(content) })
        {
            part.Headers.Authorization = new("Bearer", world.AliceDeviceToken);
            (await world.Client.SendAsync(part)).EnsureSuccessStatusCode();
        }
        (await world.SendAsync(HttpMethod.Post, $"{url}/uploads/{upload.Id}/complete", world.AliceDeviceToken)).EnsureSuccessStatusCode();
        (await world.SendAsync(HttpMethod.Post, $"{url}/move", world.AliceDeviceToken, new StorageMoveRequest(incoming, target))).EnsureSuccessStatusCode();

        Assert.Equal("Device \"alice-laptop\" uploaded \"trips/film.mkv\" (1.9 MB) to folder \"Secret\".",
            (await GetAsync($"/mine?source=folder:{folder.Id}")).Lines[0].Message);
    }
}
