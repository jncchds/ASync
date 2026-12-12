using System.Net.Http.Json;
using ASync.Api.Services;
using ASync.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace ASync.Tests.Api;

/// <summary><c>GET /api/log</c>: the server's log for admins (who may call it: <see cref="ApiSecurityTests"/>).</summary>
[Trait("Category", "Api")]
public class ApiLogTests(ApiWorld world) : IClassFixture<ApiWorld>
{
    private async Task<ServerLogPageDto> GetAsync(string query = "")
    {
        using var response = await world.SendAsync(HttpMethod.Get, $"api/log{query}", world.AliceToken);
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
        Assert.Contains(new ServerLogSourceDto(folder, LogSourceKind.Folder, "Docs"), page.Sources);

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
}
